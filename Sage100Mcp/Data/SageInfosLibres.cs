using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Options;
using Sage100Mcp.Configuration;

namespace Sage100Mcp.Data;

/// <summary>
/// Champs propres à chaque base, ajoutés à la volée au <see cref="SageCatalogue"/> : informations libres (déclarées dans
/// <c>cbSysLibre</c>, stockées dans une colonne de même nom de la table concernée) et gammes d'articles
/// (<c>P_GAMME</c>). Rien n'est codé en dur : un champ créé dans Sage devient interrogeable tout seul.
/// <para>
/// Les noms de colonnes entrent dans le SQL, mais ils viennent de la base (vérifiés dans sys.columns et mis entre
/// crochets), jamais de l'appelant.
/// </para>
/// </summary>
public sealed class SageInfosLibres(SageDatabaseRegistry registry, IOptions<SageOptions> options)
{
    /// <summary>Le taux de remplissage est mesuré sur les fiches ou documents les plus récents.</summary>
    public const int Echantillon = 20_000;

    private static readonly TimeSpan Duree = TimeSpan.FromMinutes(10);

    private sealed record InfoLibre(string Table, string Nom, string Cle, TypeChamp Type, bool Calculee, bool Masquee);
    private sealed record Gamme(int Numero, string Nom, int Position, long Articles);
    private sealed record Contenu(DateTime Lu, IReadOnlyList<InfoLibre> Infos, IReadOnlyList<Gamme> Gammes);

    private readonly ConcurrentDictionary<string, Contenu> _contenus = new();
    private readonly ConcurrentDictionary<string, (DateTime Lu, IReadOnlyDictionary<string, double> Taux)> _taux = new();

    /// <summary>L'objet du catalogue, complété des informations libres et des gammes de la base.</summary>
    public async Task<ObjetSage> CompleterAsync(string? baseSage, ObjetSage objet, CancellationToken ct)
    {
        var contenu = await LireAsync(baseSage, ct);
        var table = TablePrincipale(objet);
        var liens = objet.Liens
            .Select(l => l with { Champs = [.. l.Champs, .. Champs(contenu, l.Table, "{t}", $"{l.Nom}.libre.")] })
            .ToList();
        if (table == "F_DOCLIGNE") liens.AddRange(Gammes(contenu));
        return objet with { Champs = [.. objet.Champs, .. Champs(contenu, table, "b", "libre.")], Liens = liens };
    }

    /// <summary>Nombre d'informations libres de l'objet cachées par <c>Sage:InfosLibresMasquees</c>.</summary>
    public async Task<int> MasqueesAsync(string? baseSage, ObjetSage objet, CancellationToken ct)
        => (await LireAsync(baseSage, ct)).Infos.Count(i => i.Masquee && i.Table == TablePrincipale(objet));

    /// <summary>
    /// Taux de remplissage (0 à 100) des informations libres propres à l'objet, par nom de champ. Un zéro numérique compte
    /// comme vide : Sage l'écrit par défaut. Vide si la mesure n'aboutit pas : elle n'est qu'indicative.
    /// </summary>
    public async Task<IReadOnlyDictionary<string, double>> RemplissageAsync(string? baseSage, ObjetSage objet, CancellationToken ct)
    {
        var cle = $"{registry.Resolve(baseSage).Name}|{objet.Nom}";
        if (_taux.TryGetValue(cle, out var connu) && DateTime.UtcNow - connu.Lu < Duree) return connu.Taux;

        var champs = Champs(await LireAsync(baseSage, ct), TablePrincipale(objet), "b", "libre.");
        var taux = new Dictionary<string, double>();
        if (champs.Count > 0)
        {
            var sql = $"SELECT COUNT_BIG(*) AS n, {string.Join(", ", champs.Select((c, i) => c.Type is TypeChamp.Nombre or TypeChamp.Montant ? $"COUNT(NULLIF(c{i}, 0)) AS c{i}" : $"COUNT(c{i}) AS c{i}"))}" +
                      $"\nFROM (SELECT TOP ({Echantillon}) {string.Join(", ", champs.Select((c, i) => $"{c.Sql} AS c{i}"))}" +
                      $"\n      FROM {objet.Source}{(objet.Condition is null ? "" : $" WHERE {objet.Condition}")} ORDER BY b.cbMarq DESC) z\nOPTION (MAXDOP 1)";
            try
            {
                var ligne = (await registry.QueryAsync(baseSage, sql, null, ct, 15))[0];
                var total = SageFormat.ToLong(ligne["n"]);
                for (var i = 0; total > 0 && i < champs.Count; i++)
                    taux[champs[i].Nom] = 100.0 * SageFormat.ToLong(ligne[$"c{i}"]) / total;
            }
            catch (SqlException) { return taux; }
        }
        _taux[cle] = (DateTime.UtcNow, taux);
        return taux;
    }

    // ------------------------------------------------------------------------------------------- Traduction en champs

    private static string TablePrincipale(ObjetSage objet) => objet.Source.Split(' ')[0];

    private static List<ChampSage> Champs(Contenu contenu, string table, string alias, string prefixe)
        => contenu.Infos.Where(i => i.Table == table && !i.Masquee).Select(i =>
        {
            var colonne = $"{alias}.[{i.Nom.Replace("]", "]]")}]";
            return new ChampSage(prefixe + i.Cle, i.Type, i.Type switch
            {
                TypeChamp.Texte => $"NULLIF(LTRIM(RTRIM({colonne})), '')",
                TypeChamp.Date => SageCatalogue.DateOpt(colonne),
                _ => colonne
            }, $"Info libre « {i.Nom.Trim()} »{(i.Calculee ? ", calculée par Sage" : "")}.", Complement: true);
        }).ToList();

    /// <summary>
    /// Une gamme occupe la position 1 ou 2 selon l'article ; la ligne de document porte l'énuméré choisi (AG_No1, AG_No2),
    /// dont le numéro est unique tous articles confondus.
    /// </summary>
    private static IEnumerable<LienSage> Gammes(Contenu contenu)
    {
        var noms = new HashSet<string>();
        foreach (var g in contenu.Gammes)
        {
            var nom = Unique(noms, "gamme." + Cle(g.Nom), g.Position);
            yield return new LienSage($"gamme_{g.Numero}_{g.Position}",
                "(SELECT g.AG_No, g.EG_Enumere, CASE g.AG_Type WHEN 0 THEN a.AR_Gamme1 ELSE a.AR_Gamme2 END AS NoGamme " +
                "FROM F_ARTGAMME g INNER JOIN F_ARTICLE a ON a.AR_Ref = g.AR_Ref)",
                "AG_No", $"b.AG_No{g.Position}",
                [new(nom, TypeChamp.Texte, "NULLIF(LTRIM(RTRIM({t}.EG_Enumere)), '')",
                    $"Gamme « {g.Nom} » choisie sur la ligne ({g.Articles.ToString("N0", SageFormat.Fr)} articles en ont une).", Complement: true)],
                $"{{t}}.NoGamme = {g.Numero}");
        }
    }

    /// <summary>« Matière_Semelle » → « matiere_semelle » : un nom que le client MCP peut retaper sans piège.</summary>
    internal static string Cle(string nom)
    {
        var sb = new StringBuilder();
        foreach (var c in nom.Replace("°", "").Normalize(NormalizationForm.FormD).ToLowerInvariant())
        {
            if (CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.NonSpacingMark) continue;
            if (char.IsAsciiLetterOrDigit(c)) sb.Append(c);
            else if (sb.Length > 0 && sb[^1] != '_') sb.Append('_');
        }
        var cle = sb.ToString().Trim('_');
        return cle.Length > 0 ? cle : "champ";
    }

    private static string Unique(HashSet<string> pris, string nom, int numero)
    {
        while (!pris.Add(nom)) nom += $"_{numero}";
        return nom;
    }

    // ------------------------------------------------------------------------------------------- Lecture de la base

    private async Task<Contenu> LireAsync(string? baseSage, CancellationToken ct)
    {
        var cle = registry.Resolve(baseSage).Name;
        if (_contenus.TryGetValue(cle, out var connu) && DateTime.UtcNow - connu.Lu < Duree) return connu;

        var infos = await SansObjetAbsentAsync(baseSage,
            """
            SELECT l.CB_File, c.name AS Nom, l.CB_Pos, l.CB_Type, t.name AS TypeSql,
                   CASE WHEN l.CB_Formule <> '' THEN 1 ELSE 0 END AS Calculee
            FROM cbSysLibre l
            INNER JOIN sys.columns c ON c.object_id = OBJECT_ID(l.CB_File) AND c.name = l.CB_Name
            INNER JOIN sys.types t ON t.user_type_id = c.user_type_id
            WHERE l.CB_File IN ('F_ARTICLE', 'F_COMPTET', 'F_DOCENTETE', 'F_DOCLIGNE')
            ORDER BY l.CB_File, l.CB_Pos
            """, ct);
        var gammes = await SansObjetAbsentAsync(baseSage,
            """
            SELECT p.cbIndice AS Numero, p.G_Intitule AS Nom, x.Position, x.Articles
            FROM (SELECT z.Position, z.NoGamme, COUNT(DISTINCT z.AR_Ref) AS Articles
                  FROM (SELECT g.AG_Type + 1 AS Position, g.AR_Ref,
                               CASE g.AG_Type WHEN 0 THEN a.AR_Gamme1 ELSE a.AR_Gamme2 END AS NoGamme
                        FROM F_ARTGAMME g INNER JOIN F_ARTICLE a ON a.AR_Ref = g.AR_Ref
                        WHERE g.AG_Type IN (0, 1)) z
                  GROUP BY z.Position, z.NoGamme) x
            INNER JOIN P_GAMME p ON p.cbIndice = x.NoGamme
            WHERE p.G_Type = 0 AND p.G_Intitule <> ''
            ORDER BY p.cbIndice, x.Position
            OPTION (MAXDOP 1)
            """, ct);

        var masques = (options.Value.InfosLibresMasquees ?? []).Select(Masque).ToHashSet();
        var noms = new HashSet<string>();
        var lues = new List<InfoLibre>();
        foreach (var r in infos)
        {
            var (table, nom) = ((string)r["CB_File"]!, (string)r["Nom"]!);
            var type = TypeDe((string)r["TypeSql"]!, SageFormat.ToLong(r["CB_Type"]));
            // Un nom contenant un mot-clé de modification ferait refuser toute la requête par le garde-fou de lecture seule.
            if (type is null || SageDatabaseRegistry.MotInterdit($"[{nom}]") is not null) continue;
            var unique = Unique(noms, $"{table}.{Cle(nom)}", (int)SageFormat.ToLong(r["CB_Pos"]));
            lues.Add(new(table, nom, unique[(table.Length + 1)..], type.Value, SageFormat.ToLong(r["Calculee"]) == 1,
                masques.Contains(Cle(nom)) || masques.Contains($"{table.ToLowerInvariant()}.{Cle(nom)}")));
        }

        var contenu = new Contenu(DateTime.UtcNow, lues, gammes.Select(r => new Gamme(
            (int)SageFormat.ToLong(r["Numero"]), SageFormat.Text(r["Nom"]), (int)SageFormat.ToLong(r["Position"]),
            SageFormat.ToLong(r["Articles"]))).ToList());
        _contenus[cle] = contenu;
        return contenu;
    }

    /// <summary>« F_COMPTET.Taux de commissions » (une table) ou « Taux de commissions » (toutes les tables).</summary>
    private static string Masque(string texte)
    {
        var point = texte.IndexOf('.');
        return point > 0 && texte.StartsWith("F_", StringComparison.OrdinalIgnoreCase)
            ? $"{texte[..point].Trim().ToLowerInvariant()}.{Cle(texte[(point + 1)..])}"
            : Cle(texte);
    }

    /// <summary>Type d'après la colonne réelle ; <c>CB_Type</c> 20 ne sert qu'à reconnaître un montant.</summary>
    private static TypeChamp? TypeDe(string typeSql, long typeSage) => typeSql switch
    {
        "varchar" or "char" or "nvarchar" or "nchar" => TypeChamp.Texte,
        "datetime" or "smalldatetime" or "date" or "datetime2" => TypeChamp.Date,
        "numeric" or "decimal" or "float" or "real" or "money" or "int" or "smallint" or "tinyint" or "bigint"
            => typeSage == 20 ? TypeChamp.Montant : TypeChamp.Nombre,
        _ => null
    };

    private async Task<IReadOnlyList<IReadOnlyDictionary<string, object?>>> SansObjetAbsentAsync(string? baseSage, string sql, CancellationToken ct)
    {
        try { return await registry.QueryAsync(baseSage, sql, null, ct, 30); }
        catch (SqlException e) when (e.Number is 207 or 208) { return []; } // base sans gestion commerciale
    }
}
