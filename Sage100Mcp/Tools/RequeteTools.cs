using System.ComponentModel;
using System.Text;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using ModelContextProtocol.Server;
using Sage100Mcp.Data;
using Sage100Mcp.Licensing;

namespace Sage100Mcp.Tools;

/// <summary>
/// Requêtes libres mais bornées, pour les questions qu'aucun outil métier ne couvre : le client compose une demande
/// (objet, champs, filtres, tri), <see cref="SageRequete"/> la traduit en SQL à partir de <see cref="SageCatalogue"/>.
/// </summary>
[McpServerToolType]
public sealed class RequeteTools
{
    private const int DelaiSecondes = 30;

    public sealed record Filtre(
        [property: Description("Nom du champ, tel que donné par sage_modele_detail.")] string champ,
        [property: Description("egal, different, superieur, superieur_ou_egal, inferieur, inferieur_ou_egal, entre, dans, contient, commence_par, vide ou non_vide.")] string operateur,
        [property: Description("Texte, nombre ou date AAAA-MM-JJ ; liste [début, fin] pour entre (bornes incluses), liste de valeurs pour dans ; rien pour vide et non_vide.")] JsonElement? valeur = null);

    [McpServerTool(Name = "sage_modeles", ReadOnly = true)]
    [Description("Liste des objets Sage interrogeables avec sage_requete (clients, articles, factures et leurs lignes par article, commandes, stock, " +
                 "informations libres comprises). À n'utiliser que si aucun autre outil sage_* ne répond directement à la question.")]
    public static string Modeles(OutilsAutorises droits)
    {
        var sb = new StringBuilder("## Objets interrogeables\n\n| Objet | Contenu |\n|---|---|\n");
        foreach (var o in SageCatalogue.Objets.Where(o => droits.Autorise(o.OutilRequis))) sb.Append($"| `{o.Nom}` | {o.Description} |\n");
        return sb.Append("\nÉtape suivante : `sage_modele_detail` pour les champs d'un objet, puis `sage_requete`.").ToString();
    }

    [McpServerTool(Name = "sage_modele_detail", ReadOnly = true)]
    [Description("Champs, valeurs possibles et pièges d'un objet Sage, y compris les informations libres et gammes propres à la base " +
                 "(collection, couleur, marque…). À appeler avant sage_requete : les noms de champs " +
                 "diffèrent d'un objet à l'autre et les pièges changent la façon de poser la requête.")]
    public static async Task<string> ModeleDetail(
        SageDatabaseRegistry registry,
        SageInfosLibres infosLibres,
        OutilsAutorises droits,
        [Description("Nom de l'objet : client, article, facture_vente, ligne_facture_vente, commande_vente, ligne_commande_vente, stock… (voir sage_modeles).")] string objet,
        [Description("Nom de la base Sage (vide = base par défaut). Les informations libres changent d'une base à l'autre.")] string? base_sage = null,
        CancellationToken ct = default)
    {
        ObjetSage o;
        var taux = new Dictionary<string, double>();
        try
        {
            o = await infosLibres.CompleterAsync(base_sage, Objet(objet, droits), ct);
            // Séquentiel : ces lectures ne doivent pas charger une base de production.
            foreach (var (prefixe, source) in Sources(o))
                foreach (var (nom, valeur) in await infosLibres.RemplissageAsync(base_sage, source, ct))
                    taux[prefixe + nom] = valeur;
        }
        catch (Exception e) when (Erreur(e, objet) is not null) { return Erreur(e, objet)!; }

        var sb = new StringBuilder($"## Objet `{o.Nom}`\n\n{o.Description}\n\n| Champ | Type | Description |\n|---|---|---|\n");
        var tous = o.Champs.Concat(o.Liens.SelectMany(l => l.Champs)).ToList();
        foreach (var c in tous.Where(c => !c.Complement))
            sb.Append($"| `{c.Nom}` | {SageCatalogueTypes.Libelle(c.Type)} | {c.Description}" +
                      $"{(c.Codes is null ? "" : $" Valeurs : {string.Join(", ", c.Codes.Values)}.")} |\n");

        var complements = tous.Where(c => c.Complement).ToList();
        if (complements.Count > 0)
        {
            sb.Append("\n### Informations libres et gammes de cette base\n\n| Champ | Type | Origine | Renseigné |\n|---|---|---|---:|\n");
            foreach (var c in complements.Where(c => !Inutile(c)))
                sb.Append($"| `{c.Nom}` | {SageCatalogueTypes.Libelle(c.Type)} | {Propre(c.Description)} | {Taux(taux, c.Nom)} |\n");
            if (complements.Where(Inutile).ToList() is { Count: > 0 } vides)
                sb.Append($"\nJamais renseignés récemment : {string.Join(", ", vides.Select(c => $"`{c.Nom}`"))}.\n");
            bool Inutile(ChampSage c) => taux.TryGetValue(c.Nom, out var t) && t == 0;
        }

        sb.Append("\n### À savoir\n\n");
        if (complements.Count > 0)
            sb.Append($"- « Renseigné » est mesuré sur les {SageInfosLibres.Echantillon.ToString("N0", SageFormat.Fr)} enregistrements les plus récents, zéros exclus : prévenir l'utilisateur quand un champ peu renseigné sert à répondre.\n" +
                      "- Une même notion (couleur, taille…) peut être répartie entre une information libre et une gamme, selon les articles : les combiner avec « sinon », par exemple `article.libre.couleur sinon gamme.coloris`, si la part non renseignée est importante.\n");
        foreach (var p in o.Pieges) sb.Append($"- {p}\n");
        var lies = string.Join(", ", o.Liens.SelectMany(l => l.Champs).Where(c => !c.Complement).Select(c => $"`{c.Nom}`"));
        if (o.Liens.SelectMany(l => l.Champs).Any(c => c.Complement)) lies += " et tous les champs `….libre.…` et `gamme.…`";
        sb.Append($"- Champs liés, utilisables en affichage, filtre, tri et regroupement mais pas en calcul : {lies}.\n");
        sb.Append($"- Champs par défaut : {string.Join(", ", o.ChampsDefaut.Select(c => $"`{c}`"))}.\n");
        return sb.ToString();
    }

    [McpServerTool(Name = "sage_requete", ReadOnly = true)]
    [Description("Interroge un objet Sage en choisissant champs, filtres, regroupement et tri (lecture seule). Réservé aux " +
                 "questions qu'aucun autre outil sage_* ne couvre ; appeler d'abord sage_modele_detail pour l'objet. " +
                 "Calculs dans champs : 'nombre', 'somme:montant_ht', 'part:montant_ht' (% du total des lignes filtrées), 'moyenne:…', 'min:…', 'max:…', et 'annee:date', " +
                 "'trimestre:date', 'mois:date' ; dès qu'un calcul est présent, les autres champs servent de regroupement. " +
                 "Exemple, CA 2025 par ville : objet=facture_vente, champs=['client.ville','somme:montant_ht','nombre'], " +
                 "filtres=[{champ:'date',operateur:'entre',valeur:['2025-01-01','2025-12-31']}]. " +
                 "'champ_a sinon champ_b' prend champ_b quand champ_a est vide (affichage, regroupement et filtre). " +
                 "N'ajouter que les filtres demandés par l'utilisateur ou recommandés par sage_modele_detail.")]
    public static async Task<string> Requete(
        SageDatabaseRegistry registry,
        SageInfosLibres infosLibres,
        OutilsAutorises droits,
        [Description("Nom de l'objet : client, article, facture_vente, ligne_facture_vente, commande_vente, ligne_commande_vente, stock… (voir sage_modeles).")] string objet,
        [Description("Champs et calculs à afficher (15 au maximum). Vide = champs par défaut de l'objet.")] string[]? champs = null,
        [Description("Filtres à appliquer (15 au maximum). Vide = aucun.")] Filtre[]? filtres = null,
        [Description("Combinaison des filtres : 'et' (défaut) ou 'ou'.")] string? logique = null,
        [Description("Champ ou calcul de tri, ex. 'somme:montant_ht'. Vide = premier calcul décroissant, sinon tri naturel de l'objet.")] string? tri = null,
        [Description("Sens du tri demandé : 'croissant' (défaut) ou 'decroissant'.")] string? sens = null,
        [Description("Nombre de lignes (défaut 50, maximum 200).")] int? limite = null,
        [Description("Nom de la base Sage (vide = base par défaut).")] string? base_sage = null,
        CancellationToken ct = default)
    {
        var n = Math.Clamp(limite ?? 50, 1, SageRequete.LimiteMax);
        try
        {
            var o = await infosLibres.CompleterAsync(base_sage, Objet(objet, droits), ct);
            var ou = Choix(logique, "logique", "et", "ou");
            var decroissant = Choix(sens, "sens", "croissant", "decroissant");
            if (!string.IsNullOrWhiteSpace(sens) && string.IsNullOrWhiteSpace(tri))
                throw new RequeteInvalideException("'sens' est donné sans 'tri' : préciser le champ de tri.");

            var requete = SageRequete.Compiler(o, champs,
                filtres?.Select(f => new FiltreRequete(f.champ, f.operateur, f.valeur)).ToList(), ou,
                string.IsNullOrWhiteSpace(tri) ? null : new TriRequete(tri, decroissant), n);

            var lignes = await registry.QueryAsync(base_sage, requete.Sql, requete.Parametres, ct, DelaiSecondes);
            return Presenter(o, requete, lignes, n, filtres, ou);
        }
        catch (Exception e) when (Erreur(e, objet) is not null) { return Erreur(e, objet)!; }
    }

    [McpServerTool(Name = "sage_infos_libres", ReadOnly = true)]
    [Description("Informations libres définies dans la base Sage (champs personnalisés : collection, couleur, marque, saison…) sur les " +
                 "clients, articles, documents de vente et leurs lignes, avec leur taux de remplissage. Pour analyser ou filtrer avec l'une " +
                 "d'elles, passer ensuite par sage_modele_detail et sage_requete.")]
    public static async Task<string> InfosLibres(
        SageInfosLibres infosLibres,
        [Description("Limiter à un objet : client, article, facture_vente, ligne_facture_vente, commande_vente ou ligne_commande_vente. Vide = tous.")] string? objet = null,
        [Description("Nom de la base Sage (vide = base par défaut).")] string? base_sage = null,
        CancellationToken ct = default)
    {
        var sb = new StringBuilder("## Informations libres\n");
        try
        {
            var objets = string.IsNullOrWhiteSpace(objet) ? ObjetsAvecInfos.ToList() : [objet.Trim().ToLowerInvariant()];
            if (objets.FirstOrDefault(n => !ObjetsAvecInfos.Contains(n)) is { } inconnu)
                throw new RequeteInvalideException($"Pas d'informations libres pour '{inconnu}'. Objets possibles : {string.Join(", ", ObjetsAvecInfos)}.");

            var trouve = false;
            foreach (var nom in objets)
            {
                var source = SageCatalogue.Objet(nom);
                var champs = (await infosLibres.CompleterAsync(base_sage, source, ct)).Champs.Where(c => c.Complement).ToList();
                var masquees = await infosLibres.MasqueesAsync(base_sage, source, ct);
                if (champs.Count == 0 && masquees == 0) continue;
                trouve = true;
                var taux = await infosLibres.RemplissageAsync(base_sage, source, ct);
                sb.Append($"\n### `{nom}`\n\n| Champ | Type | Origine | Renseigné |\n|---|---|---|---:|\n");
                bool Inutile(ChampSage c) => taux.TryGetValue(c.Nom, out var t) && t == 0;
                foreach (var c in champs.Where(c => !Inutile(c)).OrderByDescending(c => taux.GetValueOrDefault(c.Nom)))
                    sb.Append($"| `{c.Nom}` | {SageCatalogueTypes.Libelle(c.Type)} | {Propre(c.Description)} | {Taux(taux, c.Nom)} |\n");
                if (champs.Where(Inutile).ToList() is { Count: > 0 } vides)
                    sb.Append($"\nJamais renseignés récemment : {string.Join(", ", vides.Select(c => $"`{c.Nom}`"))}.\n");
                if (masquees > 0) sb.Append($"\n*{masquees} autre(s) masquée(s) par la configuration.*\n");
            }
            if (!trouve) return sb.Append("\nAucune information libre dans cette base pour ces objets.").ToString();
        }
        catch (Exception e) when (Erreur(e, objet ?? "demandé") is not null) { return Erreur(e, objet ?? "demandé")!; }

        return sb.Append($"\n*« Renseigné » : mesuré sur les {SageInfosLibres.Echantillon.ToString("N0", SageFormat.Fr)} enregistrements les plus récents, zéros exclus.*").ToString();
    }

    private static readonly string[] ObjetsAvecInfos =
        ["client", "article", "facture_vente", "ligne_facture_vente", "commande_vente", "ligne_commande_vente"];

    /// <summary>Objets sur lesquels mesurer le remplissage : l'objet lui-même, puis les fiches client et article liées.</summary>
    private static IEnumerable<(string Prefixe, ObjetSage Source)> Sources(ObjetSage objet)
    {
        yield return ("", SageCatalogue.Objet(objet.Nom));
        foreach (var lien in objet.Liens.Where(l => l.Nom is "client" or "article"))
            yield return ($"{lien.Nom}.", SageCatalogue.Objet(lien.Nom));
    }

    private static string Taux(IReadOnlyDictionary<string, double> taux, string champ)
        => !taux.TryGetValue(champ, out var t) ? "—" : t is > 0 and < 1 ? "< 1 %" : $"{t.ToString("0", SageFormat.Fr)} %";

    private static ObjetSage Objet(string? nom, OutilsAutorises droits)
    {
        var objet = SageCatalogue.Objet(nom);
        return droits.Autorise(objet.OutilRequis)
            ? objet
            : throw new RequeteInvalideException($"L'objet {objet.Nom} n'est pas inclus dans votre licence.");
    }

    /// <summary>Message destiné à l'appelant, ou <c>null</c> si l'erreur n'est pas prévue.</summary>
    private static string? Erreur(Exception erreur, string? objet) => erreur switch
    {
        RequeteInvalideException or ArgumentException => $"❌ {erreur.Message}",
        SqlException { Number: -2 } => $"❌ Requête interrompue après {DelaiSecondes} s. Réessayer une fois (le premier accès à une base est plus lent), puis réduire la période ou ajouter un filtre.",
        SqlException { Number: 207 or 208 } => $"❌ L'objet {objet} n'est pas disponible dans cette base (par exemple, base sans gestion commerciale).",
        SqlException e => $"❌ SQL Server est injoignable ou surchargé (erreur {e.Number}). La demande n'est pas en cause : réessayer dans un instant.",
        _ => null
    };

    private static bool Choix(string? valeur, string parametre, string defaut, string autre)
    {
        var v = valeur?.Trim().ToLowerInvariant().Replace('é', 'e');
        if (string.IsNullOrEmpty(v) || v == defaut) return false;
        return v == autre ? true : throw new RequeteInvalideException($"'{parametre}' doit valoir '{defaut}' ou '{autre}'.");
    }

    private static string Presenter(
        ObjetSage objet, RequeteCompilee requete, IReadOnlyList<IReadOnlyDictionary<string, object?>> lignes, int limite,
        Filtre[]? filtres, bool ou)
    {
        // Rappel des critères appliqués : l'utilisateur doit pouvoir vérifier la question réellement posée.
        var criteres = filtres is { Length: > 0 }
            ? string.Join(ou ? " **ou** " : " **et** ", filtres.Select(f => Propre($"{f.champ} {f.operateur} {f.valeur}")))
            : "aucun";
        var sb = new StringBuilder($"## Requête `{objet.Nom}`\n\n*Filtres : {criteres}*\n\n");
        if (lignes.Count == 0) return sb.Append("Aucun résultat.").ToString();

        var tronque = lignes.Count > limite;
        var affichees = lignes.Take(limite).ToList();
        sb.Append(SageFormat.Table(affichees, requete.Colonnes
            .Select(c => (c.Titre, (Func<IReadOnlyDictionary<string, object?>, string>)(r => Cellule(c, r[c.Alias])))).ToArray()));

        if (requete.Agregee)
        {
            // Totaux calculés sur tous les groupes, y compris ceux que la limite masque.
            var totaux = requete.Colonnes.Where(c => c.Total is not null)
                .Select(c => $"{c.Titre} : {Cellule(c, lignes[0][c.Total!])}").ToList();
            var groupes = SageFormat.ToLong(lignes[0]["nb_groupes"]);
            if (groupes > 1 && totaux.Count > 0)
                sb.Append($"\n**Total général — {string.Join(" · ", totaux)}** ({groupes.ToString("N0", SageFormat.Fr)} groupes)\n");
            foreach (var c in requete.Colonnes.Where(c => c.Vide is not null && lignes[0][c.Vide] is not null))
                sb.Append($"\n*{c.Titre} non renseigné : {Pourcent(lignes[0][c.Vide!])} de « {requete.Mesure} ».*\n");
            if (tronque) sb.Append($"\n*{affichees.Count} groupes affichés sur {groupes.ToString("N0", SageFormat.Fr)}.*\n");
        }
        else
            sb.Append(tronque
                ? $"\n*{affichees.Count} premières lignes affichées, il y en a d'autres : ne pas les additionner ; demander 'nombre' ou 'somme:…' pour un total.*\n"
                : $"\n*{affichees.Count} ligne(s).*\n");
        return sb.ToString();
    }

    private static string Cellule(ColonneRequete colonne, object? valeur)
    {
        if (valeur is null) return colonne.Vide is null ? "—" : "(non renseigné)";
        return colonne.Type switch
        {
            TypeChamp.Montant => SageFormat.Euro(valeur),
            TypeChamp.Nombre => SageFormat.ToDecimal(valeur).ToString("#,##0.####", SageFormat.Fr),
            TypeChamp.Entier => SageFormat.ToLong(valeur).ToString("0", SageFormat.Fr),
            TypeChamp.Date => SageFormat.DateOpt(valeur),
            TypeChamp.Code => Libelle(colonne, valeur),
            TypeChamp.Pourcent => Pourcent(valeur),
            _ => Propre(SageFormat.Text(valeur)) is { Length: > 0 } t ? t : "—"
        };
    }

    private static string Pourcent(object? valeur)
        => $"{Convert.ToDouble(valeur).ToString("0.00", SageFormat.Fr)} %";

    private static string Libelle(ColonneRequete colonne, object valeur)
    {
        var code = Convert.ToInt32(valeur);
        return colonne.Codes!.TryGetValue(code, out var libelle) ? libelle : $"code {code}";
    }

    private static string Propre(string texte)
        => texte.Replace("|", "\\|").Replace("\r", " ").Replace("\n", " ").Trim();
}
