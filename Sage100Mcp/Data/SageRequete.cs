using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Sage100Mcp.Data;

public sealed record FiltreRequete(string Champ, string Operateur, JsonElement? Valeur);

public sealed record TriRequete(string Champ, bool Decroissant);

/// <summary>
/// Colonne du résultat. <paramref name="Total"/> : alias de la colonne portant le total général, le cas échéant.
/// <paramref name="Vide"/> : alias de la part (en %) des lignes où ce regroupement n'est pas renseigné.
/// </summary>
public sealed record ColonneRequete(
    string Titre, string Alias, TypeChamp Type, IReadOnlyDictionary<int, string>? Codes, string? Total, string? Vide = null);

public sealed record RequeteCompilee(
    string Sql, IReadOnlyDictionary<string, object?> Parametres, IReadOnlyList<ColonneRequete> Colonnes, bool Agregee,
    string? Mesure = null);

/// <summary>
/// Traduit une demande (objet, champs, filtres, tri) en un SELECT paramétré. Aucun texte de l'appelant n'entre dans le
/// SQL : les noms sont résolus dans <see cref="SageCatalogue"/>, les valeurs passent en paramètres.
/// <para>
/// Forme produite : une sous-requête <c>i</c> filtre, agrège et limite la table principale par clés ; les tables liées
/// ne sont jointes qu'ensuite, puis on regroupe par leurs attributs. Toujours en série (MAXDOP 1).
/// </para>
/// </summary>
public static class SageRequete
{
    public const int LimiteMax = 200;
    private const int ChampsMax = 15, FiltresMax = 15, ValeursMax = 200, TexteMax = 200, ReplisMax = 4;

    /// <summary>« a sinon b » : la valeur de a, ou celle de b quand a est vide.</summary>
    private const string Sinon = " sinon ";

    private static readonly string[] Fonctions = ["somme", "part", "moyenne", "min", "max"];
    private static readonly string[] Periodes = ["annee", "trimestre", "mois"];

    public static readonly string[] Operateurs =
    [
        "egal", "different", "superieur", "superieur_ou_egal", "inferieur", "inferieur_ou_egal",
        "entre", "dans", "contient", "commence_par", "vide", "non_vide"
    ];

    private sealed record Demande(
        string Texte, string? Fonction, ChampSage? Champ, LienSage? Lien,
        IReadOnlyList<(ChampSage Champ, LienSage? Lien)>? Replis = null)
    {
        public IEnumerable<LienSage> Liens => (Replis?.Select(r => r.Lien) ?? [Lien]).OfType<LienSage>();
        public bool Agregat => Fonction is not null && !Periodes.Contains(Fonction);
    }

    public static RequeteCompilee Compiler(
        ObjetSage objet, IReadOnlyList<string>? champs, IReadOnlyList<FiltreRequete>? filtres, bool ou,
        TriRequete? tri, int limite)
    {
        var noms = champs is { Count: > 0 } ? champs : objet.ChampsDefaut;
        if (noms.Count > ChampsMax) throw new RequeteInvalideException($"{ChampsMax} champs au maximum.");
        if (filtres?.Count > FiltresMax) throw new RequeteInvalideException($"{FiltresMax} filtres au maximum.");

        var demandes = noms.Select(n => Analyser(objet, n)).DistinctBy(d => d.Texte).ToList();
        var visibles = demandes.Count;
        var agregee = demandes.Any(d => d.Agregat);

        // Tri : demandé, sinon premier agrégat décroissant, sinon celui de l'objet.
        int rangTri;
        bool decroissant;
        if (tri is not null)
        {
            var cible = Analyser(objet, tri.Champ);
            rangTri = demandes.FindIndex(d => d.Texte == cible.Texte);
            decroissant = tri.Decroissant;
            if (rangTri < 0)
            {
                if (agregee || cible.Agregat)
                    throw new RequeteInvalideException($"Avec un regroupement, le tri doit porter sur un des champs demandés : ajouter '{cible.Texte}' à champs.");
                demandes.Add(cible);
                rangTri = demandes.Count - 1;
            }
        }
        else if (agregee)
        {
            rangTri = demandes.FindIndex(d => d.Agregat);
            decroissant = true;
        }
        else
        {
            rangTri = demandes.FindIndex(d => d.Texte == objet.TriDefaut);
            if (rangTri < 0)
            {
                demandes.Add(Analyser(objet, objet.TriDefaut));
                rangTri = demandes.Count - 1;
            }
            decroissant = objet.TriDefautDecroissant;
        }

        var parametres = new Dictionary<string, object?>();
        var jointuresFiltres = new StringBuilder();
        var conditions = (filtres ?? []).Select((f, rang) => Condition(objet, f, $"f{rang}", parametres, jointuresFiltres)).ToList();
        var where = new List<string>();
        if (objet.Condition is not null) where.Add($"({objet.Condition})");
        if (conditions.Count > 0) where.Add("(" + string.Join(ou ? " OR " : " AND ", conditions) + ")");

        var interne = new List<string>();       // colonnes de la sous-requête
        var clesInternes = new List<string>();  // GROUP BY de la sous-requête
        var externe = new List<string>();
        var clesExternes = new List<string>();
        var jointures = new StringBuilder();
        var colonnes = new List<ColonneRequete>();
        var alias = new Dictionary<string, string>();

        foreach (var lien in demandes.SelectMany(d => d.Liens).DistinctBy(l => l.Nom))
        {
            var t = $"t{alias.Count}";
            alias[lien.Nom] = t;
            interne.Add($"{lien.CleLocale} AS k_{t}");
            clesInternes.Add(lien.CleLocale);
            jointures.Append($" LEFT JOIN {lien.Table} {t} ON {t}.{lien.Cle} = i.k_{t}");
            if (lien.Condition is not null) jointures.Append($" AND {lien.Condition.Replace("{t}", t)}");
        }

        // Référence, côté requête externe, d'un champ simple ; un champ de la table principale passe par la sous-requête.
        string Reference(ChampSage champ, LienSage? lien, string? periode, string nomInterne)
        {
            if (lien is not null) return champ.Sql.Replace("{t}", alias[lien.Nom]);
            var expression = Periode(periode, champ.Sql);
            interne.Add($"{expression} AS {nomInterne}");
            clesInternes.Add(expression);
            return $"i.{nomInterne}";
        }

        // Mesure servant à dire quelle part du résultat n'a pas de valeur pour un regroupement.
        var rangMesure = demandes.FindIndex(d => d.Fonction is "somme" or "part" or "nombre");
        var mesure = $"SUM(i.c{rangMesure})";

        for (var n = 0; n < demandes.Count; n++)
        {
            string? vide = null;
            var d = demandes[n];
            var c = $"c{n}";
            string? total = null;
            var type = d.Champ?.Type ?? TypeChamp.Entier;
            if (d.Agregat)
            {
                switch (d.Fonction)
                {
                    case "nombre":
                        interne.Add($"COUNT_BIG(*) AS {c}");
                        externe.Add($"SUM(i.{c}) AS {c}");
                        total = $"SUM(SUM(i.{c})) OVER ()";
                        break;
                    case "somme":
                        interne.Add($"SUM({d.Champ!.Sql}) AS {c}");
                        externe.Add($"SUM(i.{c}) AS {c}");
                        total = $"SUM(SUM(i.{c})) OVER ()";
                        break;
                    case "part":
                        interne.Add(d.Champ is null ? $"COUNT_BIG(*) AS {c}" : $"SUM({d.Champ.Sql}) AS {c}");
                        externe.Add($"100 * CAST(SUM(i.{c}) AS float) / NULLIF(CAST(SUM(SUM(i.{c})) OVER () AS float), 0) AS {c}");
                        type = TypeChamp.Pourcent;
                        break;
                    case "moyenne":
                        interne.Add($"SUM({d.Champ!.Sql}) AS {c}, COUNT_BIG({d.Champ.Sql}) AS {c}_n");
                        externe.Add($"SUM(i.{c}) / NULLIF(SUM(i.{c}_n), 0) AS {c}");
                        break;
                    default:
                        var f = d.Fonction == "min" ? "MIN" : "MAX";
                        interne.Add($"{f}({d.Champ!.Sql}) AS {c}");
                        externe.Add($"{f}(i.{c}) AS {c}");
                        break;
                }
                if (total is not null) externe.Add($"{total} AS {c}_total");
            }
            else
            {
                var reference = d.Replis is null
                    ? Reference(d.Champ!, d.Lien, d.Fonction, c)
                    : $"COALESCE({string.Join(", ", d.Replis.Select((r, k) => SansBlanc(r.Champ, Reference(r.Champ, r.Lien, null, $"{c}_{k}"))))})";
                if (rangMesure >= 0 && n < visibles && (d.Replis is not null || d.Champ!.Complement))
                {
                    vide = $"{c}_vide";
                    externe.Add($"100 * CAST(SUM(CASE WHEN {reference} IS NULL THEN {mesure} ELSE 0 END) OVER () AS float) " +
                                $"/ NULLIF(CAST(SUM({mesure}) OVER () AS float), 0) AS {vide}");
                }
                externe.Add($"{reference} AS {c}");
                clesExternes.Add(reference);
                if (d.Fonction is not null) type = TypeChamp.Texte;
            }
            if (n < visibles)
                colonnes.Add(new(Titre(d), c, type, type == TypeChamp.Code ? d.Champ!.Codes : null, total is null ? null : $"{c}_total", vide));
        }
        if (agregee) externe.Add("COUNT_BIG(*) OVER () AS nb_groupes");

        // Une ligne de plus que demandé, pour savoir si le résultat est tronqué. En liste triée sur la table principale,
        // la limite s'applique avant les jointures.
        var haut = $"TOP ({Math.Clamp(limite, 1, LimiteMax) + 1}) ";
        var ordre = $" ORDER BY c{rangTri}{(decroissant ? " DESC" : "")}";
        var limiteInterne = !agregee && demandes[rangTri] is { Lien: null, Replis: null };

        var sql = new StringBuilder("SELECT ").Append(haut).AppendJoin(", ", externe)
            .Append("\nFROM (SELECT ").Append(limiteInterne ? haut : "").AppendJoin(", ", interne)
            .Append("\n      FROM ").Append(objet.Source).Append(jointuresFiltres);
        if (where.Count > 0) sql.Append("\n      WHERE ").AppendJoin(" AND ", where);
        if (agregee && clesInternes.Count > 0) sql.Append("\n      GROUP BY ").AppendJoin(", ", clesInternes.Distinct());
        if (limiteInterne) sql.Append(ordre);
        sql.Append(") i").Append(jointures);
        if (agregee && clesExternes.Count > 0) sql.Append("\nGROUP BY ").AppendJoin(", ", clesExternes);
        sql.Append('\n').Append(ordre).Append("\nOPTION (MAXDOP 1)");

        return new(sql.ToString(), parametres, colonnes, agregee, rangMesure < 0 ? null : Titre(demandes[rangMesure]));
    }

    // ------------------------------------------------------------------------------------------- Champs

    private static Demande Analyser(ObjetSage objet, string? texte)
    {
        var brut = (texte ?? "").Trim().ToLowerInvariant();
        if (brut == "nombre") return new(brut, "nombre", null, null);
        if (brut.Contains(Sinon))
        {
            var replis = Replis(objet, brut);
            return new(string.Join(Sinon, replis.Select(r => r.Champ.Nom)), null, replis[0].Champ, null, replis);
        }

        var deuxPoints = brut.IndexOf(':');
        if (deuxPoints < 0)
        {
            var (simple, lienSimple) = SageCatalogue.Champ(objet, brut);
            return new(simple.Nom, null, simple, lienSimple);
        }

        var fonction = brut[..deuxPoints].Trim();
        if (!Fonctions.Contains(fonction) && !Periodes.Contains(fonction))
            throw new RequeteInvalideException($"Fonction inconnue : '{fonction}'. Possibles : nombre (seul), {string.Join(", ", Fonctions.Concat(Periodes))}.");

        if (fonction == "part" && brut[(deuxPoints + 1)..].Trim() == "nombre") return new("part:nombre", fonction, null, null);

        var (champ, lien) = SageCatalogue.Champ(objet, brut[(deuxPoints + 1)..]);
        if (lien is not null)
            throw new RequeteInvalideException($"'{fonction}' ne s'applique qu'aux champs propres à {objet.Nom}, pas à '{champ.Nom}'.");
        var compatible = fonction switch
        {
            "somme" or "part" or "moyenne" => champ.Type is TypeChamp.Nombre or TypeChamp.Montant,
            "min" or "max" => champ.Type is TypeChamp.Nombre or TypeChamp.Montant or TypeChamp.Date,
            _ => champ.Type is TypeChamp.Date
        };
        if (!compatible)
            throw new RequeteInvalideException($"'{fonction}' ne s'applique pas au champ '{champ.Nom}' ({SageCatalogueTypes.Libelle(champ.Type)}).");
        return new($"{fonction}:{champ.Nom}", fonction, champ, null);
    }

    private static List<(ChampSage Champ, LienSage? Lien)> Replis(ObjetSage objet, string texte)
    {
        var replis = texte.Trim().ToLowerInvariant().Split(Sinon).Select(p => SageCatalogue.Champ(objet, p)).ToList();
        if (replis.Count > ReplisMax) throw new RequeteInvalideException($"{ReplisMax} champs au maximum dans un « sinon ».");
        if (replis[0].Champ.Type == TypeChamp.Code || replis.Any(r => r.Champ.Type != replis[0].Champ.Type))
            throw new RequeteInvalideException($"« sinon » ne combine que des champs de même type, hors listes : {string.Join(", ", replis.Select(r => $"{r.Champ.Nom} ({SageCatalogueTypes.Libelle(r.Champ.Type)})"))}.");
        return replis;
    }

    private static string SansBlanc(ChampSage champ, string sql)
        => champ.Type == TypeChamp.Texte && !champ.Complement ? $"NULLIF(LTRIM(RTRIM({sql})), '')" : sql;

    private static string Periode(string? periode, string sql) => periode switch
    {
        "annee" => $"CONVERT(char(4), {sql}, 126)",
        "mois" => $"CONVERT(char(7), {sql}, 126)",
        "trimestre" => $"CONVERT(char(4), {sql}, 126) + '-T' + DATENAME(quarter, {sql})",
        _ => sql
    };

    private static string Titre(Demande d) => d.Fonction switch
    {
        null => d.Replis is null ? d.Champ!.Nom : d.Texte,
        "part" => $"% {d.Champ?.Nom ?? "nombre"}",
        "nombre" => "nombre",
        "annee" => $"année ({d.Champ!.Nom})",
        "mois" or "trimestre" => $"{d.Fonction} ({d.Champ!.Nom})",
        _ => $"{d.Fonction} {d.Champ!.Nom}"
    };

    // ------------------------------------------------------------------------------------------- Filtres

    private static string Condition(
        ObjetSage objet, FiltreRequete filtre, string alias, Dictionary<string, object?> parametres, StringBuilder jointures)
    {
        var operateur = (filtre.Operateur ?? "").Trim().ToLowerInvariant();
        if (!Operateurs.Contains(operateur))
            throw new RequeteInvalideException($"Opérateur inconnu : '{filtre.Operateur}'. Possibles : {string.Join(", ", Operateurs)}.");
        if (filtre.Champ?.Contains(':') == true)
            throw new RequeteInvalideException($"Filtre sur '{filtre.Champ}' impossible : filtrer sur un champ simple (pour une période, utiliser entre sur la date).");

        if (filtre.Champ?.ToLowerInvariant().Contains(Sinon) == true)
            return ConditionReplis(Replis(objet, filtre.Champ), filtre, operateur);

        var (champ, lien) = SageCatalogue.Champ(objet, filtre.Champ);

        // « different » et « vide » sont la négation de « egal » et « non_vide » : les valeurs absentes et les liens
        // rompus y répondent, ce qu'un <> SQL laisserait de côté.
        var negation = operateur is "different" or "vide";
        var positif = operateur switch { "different" => "egal", "vide" => "non_vide", _ => operateur };

        var expression = lien is null ? champ.Sql : champ.Sql.Replace("{t}", "f");
        var condition = $"{expression} IS NOT NULL" + Comparaison(champ, expression, positif, filtre.Valeur, parametres);
        if (lien is null)
            return negation ? $"NOT ({condition})" : $"({condition})";

        // Jointure sur les seules clés retenues (uniques : aucune ligne dupliquée) plutôt que IN / NOT IN, dont la
        // négation ou la combinaison par OR relit la table liée à chaque ligne et ne rend plus la main.
        jointures.Append($"\n      LEFT JOIN (SELECT f.{lien.Cle} AS k FROM {lien.Table} f WHERE {condition}" +
                         (lien.Condition is null ? "" : $" AND {lien.Condition.Replace("{t}", "f")}") +
                         $") {alias} ON {alias}.k = {lien.CleLocale}");
        return $"{alias}.k IS {(negation ? "" : "NOT ")}NULL";

        // « a sinon b » : c'est la première valeur renseignée, et elle seule, qui est comparée.
        string ConditionReplis(List<(ChampSage Champ, LienSage? Lien)> replis, FiltreRequete demande, string op)
        {
            var numero = 0;
            string Un(ChampSage c, string o)
                => Condition(objet, new(c.Nom, o, demande.Valeur), $"{alias}_{numero++}", parametres, jointures);

            var cas = replis.Select((r, k) => "(" + string.Join(" AND ",
                replis.Take(k).Select(p => Un(p.Champ, "vide")).Append(Un(r.Champ, op switch
                {
                    "different" => "egal", "vide" => "non_vide", _ => op
                }))) + ")").ToList();
            return $"{(op is "different" or "vide" ? "NOT " : "")}({string.Join(" OR ", cas)})";
        }
    }

    private static string Comparaison(
        ChampSage champ, string expression, string operateur, JsonElement? valeur, Dictionary<string, object?> parametres)
    {
        string Param(object v)
        {
            var nom = $"@p{parametres.Count}";
            parametres[nom] = v;
            // Les colonnes Sage sont en varchar : un paramètre nvarchar ferait convertir la colonne et perdre l'index.
            return v is string ? $"CAST({nom} AS varchar(255))" : nom;
        }

        if (operateur == "non_vide")
            return champ.Type == TypeChamp.Texte ? $" AND {expression} <> ''" : "";

        if (operateur is "contient" or "commence_par")
        {
            if (champ.Type != TypeChamp.Texte)
                throw new RequeteInvalideException($"'{operateur}' ne s'applique qu'à un champ texte, pas à '{champ.Nom}'.");
            var texte = ((string)Convertir(champ, Unique(champ, valeur)))
                .Replace("[", "[[]").Replace("%", "[%]").Replace("_", "[_]");
            return $" AND {expression} LIKE {Param(operateur == "contient" ? $"%{texte}%" : $"{texte}%")}";
        }

        if (operateur is "entre" or "dans")
        {
            if (valeur is not { ValueKind: JsonValueKind.Array } liste)
                throw new RequeteInvalideException($"'{operateur}' sur '{champ.Nom}' attend une liste de valeurs.");
            var valeurs = liste.EnumerateArray().Select(v => Convertir(champ, v)).ToList();
            if (operateur == "entre")
            {
                Ordonnable(champ, operateur);
                if (valeurs.Count != 2)
                    throw new RequeteInvalideException($"'entre' sur '{champ.Nom}' attend exactement deux valeurs : [début, fin].");
                return $" AND {expression} >= {Param(valeurs[0])}" +
                       (valeurs[1] is DateTime fin ? $" AND {expression} < {Param(fin.AddDays(1))}" : $" AND {expression} <= {Param(valeurs[1])}");
            }
            if (valeurs.Count is 0 or > ValeursMax)
                throw new RequeteInvalideException($"'dans' sur '{champ.Nom}' attend de 1 à {ValeursMax} valeurs.");
            return $" AND {expression} IN ({string.Join(", ", valeurs.Select(Param))})";
        }

        var v = Convertir(champ, Unique(champ, valeur));
        if (operateur != "egal") Ordonnable(champ, operateur);

        // Une date désigne la journée entière.
        if (v is DateTime jour)
            return operateur switch
            {
                "egal" => $" AND {expression} >= {Param(jour)} AND {expression} < {Param(jour.AddDays(1))}",
                "superieur" => $" AND {expression} >= {Param(jour.AddDays(1))}",
                "superieur_ou_egal" => $" AND {expression} >= {Param(jour)}",
                "inferieur" => $" AND {expression} < {Param(jour)}",
                _ => $" AND {expression} < {Param(jour.AddDays(1))}"
            };

        var signe = operateur switch
        {
            "egal" => "=", "superieur" => ">", "superieur_ou_egal" => ">=", "inferieur" => "<", _ => "<="
        };
        return $" AND {expression} {signe} {Param(v)}";
    }

    private static void Ordonnable(ChampSage champ, string operateur)
    {
        if (champ.Type == TypeChamp.Code)
            throw new RequeteInvalideException($"'{operateur}' ne s'applique pas à '{champ.Nom}' : utiliser egal, different ou dans.");
    }

    private static JsonElement Unique(ChampSage champ, JsonElement? valeur)
        => valeur is { ValueKind: JsonValueKind.String or JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False } v
            ? v
            : throw new RequeteInvalideException($"Une valeur simple est attendue pour '{champ.Nom}' (valeur absente ou liste).");

    private static object Convertir(ChampSage champ, JsonElement valeur)
    {
        var texte = valeur.ValueKind == JsonValueKind.String ? valeur.GetString()!.Trim() : valeur.GetRawText();
        RequeteInvalideException Refus(string attendu) => new($"Valeur '{texte}' invalide pour '{champ.Nom}' : {attendu}.");

        switch (champ.Type)
        {
            case TypeChamp.Texte:
                if (valeur.ValueKind is not (JsonValueKind.String or JsonValueKind.Number)) throw Refus("texte attendu");
                return texte.Length <= TexteMax ? texte : throw Refus($"{TexteMax} caractères au maximum");
            case TypeChamp.Entier:
                return int.TryParse(texte, NumberStyles.Integer, CultureInfo.InvariantCulture, out var entier)
                    ? entier : throw Refus("nombre entier attendu");
            case TypeChamp.Nombre or TypeChamp.Montant:
                return decimal.TryParse(texte, NumberStyles.Float, CultureInfo.InvariantCulture, out var nombre)
                    ? nombre : throw Refus("nombre attendu, avec un point décimal");
            case TypeChamp.Date:
                return DateTime.TryParseExact(texte, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
                       && date.Year is >= 1900 and < 9999
                    ? date : throw Refus("date AAAA-MM-JJ attendue");
            default:
                var cherche = texte switch { "true" => "oui", "false" => "non", _ => texte };
                foreach (var (code, libelle) in champ.Codes!)
                    if (cherche == code.ToString(CultureInfo.InvariantCulture)
                        || string.Compare(cherche, libelle, SageFormat.Fr, CompareOptions.IgnoreCase | CompareOptions.IgnoreNonSpace) == 0)
                        return code;
                throw Refus($"valeurs possibles : {string.Join(", ", champ.Codes.Values)}");
        }
    }
}

public static class SageCatalogueTypes
{
    public static string Libelle(TypeChamp type) => type switch
    {
        TypeChamp.Texte => "texte",
        TypeChamp.Entier => "entier",
        TypeChamp.Nombre => "nombre",
        TypeChamp.Montant => "montant",
        TypeChamp.Date => "date",
        TypeChamp.Pourcent => "pourcentage",
        _ => "liste"
    };
}
