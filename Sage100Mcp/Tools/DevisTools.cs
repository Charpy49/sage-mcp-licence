using System.ComponentModel;
using System.Text;
using ModelContextProtocol.Server;
using Sage100Mcp.Data;

namespace Sage100Mcp.Tools;

/// <summary>
/// Devis clients (ventes, DO_Domaine = 0, DO_Type = 0) et leur pendant achats, les demandes d'achat (DO_Domaine = 1,
/// DO_Type = 10) : liste, détail et taux de transformation. Chaque outil vente/achat partage son corps via un
/// <see cref="Cote"/>.
/// <para>
/// Transformation : Sage <b>supprime</b> le devis quand il est entièrement transformé (sauf s'il est conservé, statut
/// 4) ; la trace qui reste est sur les lignes des documents aval (commande, préparation, BL, facture), dont
/// <c>DL_PieceDE</c> / <c>DL_DateDE</c> désignent le devis d'origine. Un devis émis sur une période = les entêtes
/// encore présentes ∪ les <c>DL_PieceDE</c> dont <c>DL_DateDE</c> tombe dans la période. Lignes et entêtes sont lus
/// séparément et recoupés en C# (jamais de jointure sur DO_Piece, voir CLAUDE.md).
/// </para>
/// <para>
/// Statuts (déduits des données, CRISTAL_ET_BRONZE et MARGOT) : 0 = en cours (saisi), 1 = confirmé, 2 = accepté,
/// 3 = refusé (aucun document aval), 4 = transformé mais conservé (95 % ont un document aval).
/// </para>
/// </summary>
[McpServerToolType]
public sealed class DevisTools
{
    private sealed record Cote(bool Achat)
    {
        public int Domaine => Achat ? 1 : 0;
        public int TypeDevis => Achat ? 10 : 0;
        /// <summary>Documents aval porteurs de DL_PieceDE (hors retours et avoirs).</summary>
        public string TypesAval => Achat ? "11, 12, 13, 16, 17" : "1, 2, 3, 6, 7";
        public string Doc => Achat ? "demande d'achat" : "devis";
        public string Docs => Achat ? "demandes d'achat" : "devis";
        public string DocTitre => Achat ? "Demande d'achat" : "Devis";
        public string DocsTitre => Achat ? "Demandes d'achat" : "Devis clients";
        public string Tiers => Achat ? "Fournisseur" : "Client";
        public string Collab => Achat ? "Acheteur" : "Commercial";
        public string Transforme => Achat ? "transformée" : "transformé";
        /// <summary>Accord au féminin (« demande ») : "e" ou "".</summary>
        public string E => Achat ? "e" : "";
        public string LeDoc => Achat ? "la demande d'achat" : "le devis";
        public string Ils => Achat ? "elles" : "ils";
    }

    private static readonly Cote Ventes = new(false);
    private static readonly Cote Achats = new(true);

    // ------------------------------------------------------------------------------------------- Liste

    [McpServerTool(Name = "sage_devis_clients")]
    [Description("Liste des devis clients Sage, un par ligne : n°, date, client, référence, commercial, montant HT, " +
                 "statut (en cours, accepté, refusé, transformé), ancienneté et document issu du devis le cas échéant. " +
                 "Filtres par client, commercial, statut, période et montant. Par défaut : les 12 derniers mois. " +
                 "Vue agrégée par client : sage_devis_clients_en_cours ; transformation : sage_taux_transformation_devis.")]
    public static Task<string> DevisClients(
        SageDatabaseRegistry registry,
        [Description("Client : code tiers exact ou partie de l'intitulé. Vide = tous.")] string? client = null,
        [Description("Statut : 'tous' (défaut), 'en_cours' (saisis ou confirmés), 'accepte', 'refuse' ou 'transforme' (devis transformés et conservés).")] string? statut = null,
        [Description("Commercial : n° de collaborateur ou partie du nom. Vide = tous.")] string? commercial = null,
        [Description("Date d'émission de début AAAA-MM-JJ (défaut : il y a 12 mois).")] string? date_debut = null,
        [Description("Date d'émission de fin AAAA-MM-JJ (défaut : aujourd'hui).")] string? date_fin = null,
        [Description("Montant HT minimal (vide = pas de minimum).")] decimal? montant_min = null,
        [Description("Tri : 'date' (défaut, plus récents d'abord), 'montant' ou 'anciennete'.")] string? tri = null,
        [Description("Nombre maximum de devis (défaut 50).")] int? limite = null,
        [Description("Nom de la base Sage (vide = base par défaut).")] string? base_sage = null,
        CancellationToken ct = default)
        => ListeAsync(registry, Ventes, client, statut, commercial, date_debut, date_fin, montant_min, tri, limite, base_sage, ct);

    [McpServerTool(Name = "sage_demandes_achat")]
    [Description("Liste des demandes d'achat Sage (documents d'achat DO_Type = 10), une par ligne : n°, date, " +
                 "fournisseur, référence, acheteur, montant HT, statut, ancienneté et document d'achat qui en est issu " +
                 "le cas échéant. Filtres par fournisseur, acheteur, statut, période et montant. Par défaut : les 12 " +
                 "derniers mois. Vue agrégée : sage_demandes_achat_en_cours ; transformation : " +
                 "sage_taux_transformation_demandes_achat.")]
    public static Task<string> DemandesAchat(
        SageDatabaseRegistry registry,
        [Description("Fournisseur : code tiers exact ou partie de l'intitulé. Vide = tous.")] string? fournisseur = null,
        [Description("Statut : 'tous' (défaut), 'en_cours', 'accepte', 'refuse' ou 'transforme'.")] string? statut = null,
        [Description("Acheteur : n° de collaborateur ou partie du nom. Vide = tous.")] string? acheteur = null,
        [Description("Date d'émission de début AAAA-MM-JJ (défaut : il y a 12 mois).")] string? date_debut = null,
        [Description("Date d'émission de fin AAAA-MM-JJ (défaut : aujourd'hui).")] string? date_fin = null,
        [Description("Montant HT minimal (vide = pas de minimum).")] decimal? montant_min = null,
        [Description("Tri : 'date' (défaut, plus récentes d'abord), 'montant' ou 'anciennete'.")] string? tri = null,
        [Description("Nombre maximum de demandes (défaut 50).")] int? limite = null,
        [Description("Nom de la base Sage (vide = base par défaut).")] string? base_sage = null,
        CancellationToken ct = default)
        => ListeAsync(registry, Achats, fournisseur, statut, acheteur, date_debut, date_fin, montant_min, tri, limite, base_sage, ct);

    private static async Task<string> ListeAsync(
        SageDatabaseRegistry registry, Cote c, string? tiers, string? statut, string? collab, string? date_debut,
        string? date_fin, decimal? montant_min, string? tri, int? limite, string? base_sage, CancellationToken ct)
    {
        var n = Math.Clamp(limite ?? 50, 1, 500);
        var (from, to) = PeriodeGlissante(date_debut, date_fin);
        var prms = new Dictionary<string, object?> { ["@from"] = from, ["@to"] = to };
        var filtres = new List<string>
        {
            $"d.DO_Domaine = {c.Domaine}", $"d.DO_Type = {c.TypeDevis}", "d.DO_Date BETWEEN @from AND @to"
        };
        var libelles = new List<string>();

        if (!string.IsNullOrWhiteSpace(tiers))
        {
            filtres.Add("(d.DO_Tiers = @tiers OR d.DO_Tiers IN (SELECT CT_Num FROM F_COMPTET WHERE CT_Intitule LIKE @tiersLike))");
            prms["@tiers"] = tiers.Trim();
            prms["@tiersLike"] = $"%{tiers.Trim()}%";
            libelles.Add($"{c.Tiers.ToLowerInvariant()} « {tiers.Trim()} »");
        }
        if (!string.IsNullOrWhiteSpace(collab))
        {
            filtres.Add(int.TryParse(collab.Trim(), out var coNo)
                ? $"d.CO_No = {coNo}"
                : "d.CO_No IN (SELECT CO_No FROM F_COLLABORATEUR WHERE CO_Nom LIKE @co OR CO_Prenom LIKE @co OR (CO_Prenom + ' ' + CO_Nom) LIKE @co)");
            prms["@co"] = $"%{collab.Trim()}%";
            libelles.Add($"{c.Collab.ToLowerInvariant()} « {collab.Trim()} »");
        }
        var statuts = (statut?.Trim().ToLowerInvariant().Replace('é', 'e').Replace(' ', '_')) switch
        {
            "en_cours" or "encours" or "ouvert" => "0, 1",
            "accepte" or "acceptes" => "2",
            "refuse" or "refuses" or "perdu" => "3",
            "transforme" or "transformes" => "4",
            _ => null
        };
        if (statuts is not null)
        {
            filtres.Add($"d.DO_Statut IN ({statuts})");
            libelles.Add($"statut {statut!.Trim()}");
        }
        if (montant_min is decimal min)
        {
            filtres.Add("d.DO_TotalHT >= @min");
            prms["@min"] = min;
            libelles.Add($"montant ≥ {SageFormat.Euro(min)}");
        }

        var ordre = (tri?.Trim().ToLowerInvariant()) switch
        {
            "montant" => "d.DO_TotalHT DESC",
            "anciennete" or "ancienneté" => "d.DO_Date ASC, d.DO_Piece",
            _ => "d.DO_Date DESC, d.DO_Piece DESC"
        };
        var where = string.Join(" AND ", filtres);

        var rows = await registry.QueryAsync(base_sage,
            $@"SELECT TOP ({n}) d.DO_Piece, d.DO_Date, d.DO_Tiers, d.DO_Ref, d.CO_No, d.DO_TotalHT, d.DO_Statut
               FROM F_DOCENTETE d WHERE {where} ORDER BY {ordre}", prms, ct);

        var portee = $"{SagePeriod.Describe(from, to)}{(libelles.Count > 0 ? $" ({string.Join(", ", libelles)})" : "")}";
        if (rows.Count == 0) return $"Aucun{(c.Achat ? "e" : "")} {c.Doc} {portee}.";

        // Synthèse par statut sur tout le filtre (le TOP ne porte que sur l'affichage).
        var synthese = await registry.QueryAsync(base_sage,
            $"SELECT d.DO_Statut, COUNT(*) AS Nb, SUM(d.DO_TotalHT) AS HT FROM F_DOCENTETE d WHERE {where} GROUP BY d.DO_Statut",
            prms, ct);

        var pieces = rows.Select(r => SageFormat.Text(r["DO_Piece"])).ToList();
        var suites = await SuitesAsync(registry, base_sage, c, pieces, ct);
        var noms = await IntitulesAsync(registry, base_sage, rows.Select(r => SageFormat.Text(r["DO_Tiers"])), ct);
        var collabs = await CollaborateursAsync(registry, base_sage, ct);
        var today = DateTime.Today;

        var sb = new StringBuilder($"## {c.DocsTitre} {portee}\n\n");
        sb.Append(SageFormat.Table(rows,
            ("N°", r => Txt(r["DO_Piece"])),
            ("Date", r => SageFormat.Date(r["DO_Date"])),
            (c.Tiers, r => Txt(r["DO_Tiers"])),
            ("Intitulé", r => Txt(noms.GetValueOrDefault(SageFormat.Text(r["DO_Tiers"]), ""))),
            ("Référence", r => Txt(r["DO_Ref"])),
            (c.Collab, r => Txt(collabs.GetValueOrDefault(SageFormat.ToLong(r["CO_No"]), ""))),
            ("Montant HT", r => SageFormat.Euro(r["DO_TotalHT"])),
            ("Statut", r => Statut(SageFormat.ToLong(r["DO_Statut"]), c)),
            ("Âge", r => $"{(today - (DateTime)r["DO_Date"]!).Days:N0} j"),
            ("Suite", r => suites.TryGetValue(SageFormat.Text(r["DO_Piece"]), out var s) ? s.Libelle : "")));

        var nb = synthese.Sum(s => SageFormat.ToLong(s["Nb"]));
        var ht = synthese.Sum(s => SageFormat.ToDecimal(s["HT"]));
        sb.Append($"\n**Total : {nb:N0} {c.Docs} · {SageFormat.Euro(ht)} HT**");
        sb.Append(" — " + string.Join(" · ", synthese.OrderBy(s => SageFormat.ToLong(s["DO_Statut"])).Select(s =>
            $"{Statut(SageFormat.ToLong(s["DO_Statut"]), c).ToLowerInvariant()} : {SageFormat.ToLong(s["Nb"]):N0} ({SageFormat.Euro(s["HT"])})")) + "\n");
        if (nb > rows.Count) sb.Append($"\n*{rows.Count:N0} {c.Docs} affiché{c.E}s sur {nb:N0}.*\n");
        sb.Append($"\n*Les {c.Docs} entièrement {c.Transforme}s sont supprimé{c.E}s par Sage et n'apparaissent plus ici : " +
                  $"voir sage_taux_transformation_{(c.Achat ? "demandes_achat" : "devis")}.*\n");
        return sb.ToString();
    }

    // ------------------------------------------------------------------------------------------- Détail

    [McpServerTool(Name = "sage_detail_devis")]
    [Description("Détail d'un devis client par son numéro : client, date, commercial, statut, montants, lignes " +
                 "(article, quantité, prix, montant) et documents qui en sont issus (commande, BL, facture). " +
                 "Retrouve aussi un devis entièrement transformé, que Sage a supprimé, par ses documents aval.")]
    public static Task<string> DetailDevis(
        SageDatabaseRegistry registry,
        [Description("Numéro du devis.")] string? piece = null,
        [Description("Nom de la base Sage (vide = base par défaut).")] string? base_sage = null,
        CancellationToken ct = default)
        => DetailAsync(registry, Ventes, piece, base_sage, ct);

    [McpServerTool(Name = "sage_detail_demande_achat")]
    [Description("Détail d'une demande d'achat par son numéro : fournisseur, date, acheteur, statut, montants, lignes " +
                 "et documents d'achat qui en sont issus (commande, réception, facture). Retrouve aussi une demande " +
                 "entièrement transformée, que Sage a supprimée, par ses documents aval.")]
    public static Task<string> DetailDemandeAchat(
        SageDatabaseRegistry registry,
        [Description("Numéro de la demande d'achat.")] string? piece = null,
        [Description("Nom de la base Sage (vide = base par défaut).")] string? base_sage = null,
        CancellationToken ct = default)
        => DetailAsync(registry, Achats, piece, base_sage, ct);

    private static async Task<string> DetailAsync(
        SageDatabaseRegistry registry, Cote c, string? piece, string? base_sage, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(piece)) return $"Indiquez le numéro de {c.Doc} (paramètre `piece`).";
        var p = piece.Trim();
        var prms = new Dictionary<string, object?> { ["@p"] = p };

        var entetes = await registry.QueryAsync(base_sage,
            $@"SELECT TOP 1 d.DO_Piece, d.DO_Date, d.DO_Ref, d.DO_Tiers, c.CT_Intitule, d.CO_No, d.DO_Statut,
                      d.DO_TotalHT, d.DO_TotalTTC, d.DO_DateLivr
               FROM F_DOCENTETE d LEFT JOIN F_COMPTET c ON c.CT_Num = d.DO_Tiers
               WHERE d.DO_Domaine = {c.Domaine} AND d.DO_Type = {c.TypeDevis} AND d.DO_Piece = @p
               ORDER BY d.DO_Date DESC", prms, ct);

        var aval = await registry.QueryAsync(base_sage,
            $@"SELECT DO_Type, DO_Piece, DO_Date, MIN(DL_DateDE) AS DateDE, MAX(CT_Num) AS Tiers,
                      COUNT(*) AS NbLignes, SUM(DL_MontantHT) AS HT
               FROM F_DOCLIGNE
               WHERE DO_Domaine = {c.Domaine} AND DO_Type IN ({c.TypesAval}) AND DL_PieceDE = @p
               GROUP BY DO_Type, DO_Piece, DO_Date
               ORDER BY DO_Date, DO_Type", prms, ct);

        if (entetes.Count == 0 && aval.Count == 0)
            return $"{c.DocTitre} « {p} » introuvable, ni dans les {c.Docs} ni comme origine d'un document.";

        var collabs = await CollaborateursAsync(registry, base_sage, ct);
        var sb = new StringBuilder();

        if (entetes.Count > 0)
        {
            var h = entetes[0];
            var date = (DateTime)h["DO_Date"]!;
            sb.Append($"## {c.DocTitre} {Txt(h["DO_Piece"])}\n\n");
            sb.AppendLine($"- **{c.Tiers}** : {Txt(h["DO_Tiers"])} — {Txt(h["CT_Intitule"])}");
            sb.AppendLine($"- **Date** : {SageFormat.Date(date)} ({(DateTime.Today - date).Days:N0} jours)");
            sb.AppendLine($"- **Statut** : {Statut(SageFormat.ToLong(h["DO_Statut"]), c)}");
            if (collabs.GetValueOrDefault(SageFormat.ToLong(h["CO_No"]), "") is { Length: > 0 } nom)
                sb.AppendLine($"- **{c.Collab}** : {Txt(nom)}");
            if (SageFormat.Text(h["DO_Ref"]) is { Length: > 0 } reference) sb.AppendLine($"- **Référence** : {Txt(reference)}");
            if (h["DO_DateLivr"] is DateTime livr && livr.Year >= 1900)
                sb.AppendLine($"- **{(c.Achat ? "Réception" : "Livraison")} souhaitée** : {SageFormat.Date(livr)}");
            sb.AppendLine($"- **Total HT** : {SageFormat.Euro(h["DO_TotalHT"])} · **TTC** : {SageFormat.Euro(h["DO_TotalTTC"])}");

            var lignes = await registry.QueryAsync(base_sage,
                $@"SELECT DL_Ligne, AR_Ref, DL_Design, DL_Qte, DL_PrixUnitaire, DL_Remise01REM_Valeur AS Remise, DL_Remise01REM_Type AS RemiseType, DL_MontantHT
                   FROM F_DOCLIGNE
                   WHERE DO_Domaine = {c.Domaine} AND DO_Type = {c.TypeDevis} AND DO_Piece = @p AND DO_Date = @d
                   ORDER BY DL_Ligne",
                new Dictionary<string, object?> { ["@p"] = p, ["@d"] = date }, ct);
            // Lignes de commentaire (sans article) : texte seul ; lignes entièrement vides : ignorées.
            static bool Article(IReadOnlyDictionary<string, object?> r) =>
                SageFormat.Text(r["AR_Ref"]).Length > 0 || SageFormat.ToDecimal(r["DL_MontantHT"]) != 0;
            var nbArticles = lignes.Count(Article);
            lignes = lignes.Where(r => Article(r) || SageFormat.Text(r["DL_Design"]).Length > 0).ToList();
            if (nbArticles > 0)
            {
                sb.AppendLine();
                sb.Append(SageFormat.Table(lignes,
                    ("Réf.", r => Txt(r["AR_Ref"])),
                    ("Désignation", r => Article(r) ? Txt(r["DL_Design"]) : $"*{Txt(r["DL_Design"])}*"),
                    ("Qté", r => Article(r) ? SageFormat.ToDecimal(r["DL_Qte"]).ToString("#,##0.###", SageFormat.Fr) : ""),
                    ("PU HT", r => Article(r) ? SageFormat.Euro(r["DL_PrixUnitaire"]) : ""),
                    // REM_Type : 0 = montant unitaire, 1 = pourcentage.
                    ("Remise", r => SageFormat.ToDecimal(r["Remise"]) is var rem && rem != 0
                        ? SageFormat.ToLong(r["RemiseType"]) == 1 ? rem.ToString("0.##", SageFormat.Fr) + " %" : SageFormat.Euro(rem)
                        : ""),
                    ("Montant HT", r => Article(r) ? SageFormat.Euro(r["DL_MontantHT"]) : "")));
                sb.AppendLine($"\n*{nbArticles} ligne(s) d'article restant sur {c.LeDoc} (commentaires en italique).*");
            }
            else sb.AppendLine($"\n*Aucune ligne restante sur {c.LeDoc}.*");
        }
        else
        {
            sb.Append($"## {c.DocTitre} {Txt(p)} — {c.Transforme} intégralement\n\n");
            sb.AppendLine($"Sage a supprimé {(c.Achat ? "cette demande" : "ce devis")} lors de sa transformation ; " +
                          "il n'en reste que la trace sur les documents ci-dessous.");
            sb.AppendLine($"- **Date d'émission** : {SageFormat.DateOpt(aval.Min(a => (DateTime)a["DateDE"]!))}");
            var tiers = aval.Select(a => SageFormat.Text(a["Tiers"])).FirstOrDefault(t => t.Length > 0) ?? "";
            if (tiers.Length > 0)
            {
                var noms = await IntitulesAsync(registry, base_sage, [tiers], ct);
                sb.AppendLine($"- **{c.Tiers}** : {Txt(tiers)} — {Txt(noms.GetValueOrDefault(tiers, ""))}");
            }
        }

        if (aval.Count > 0)
        {
            sb.Append($"\n### Documents issus {(c.Achat ? "de la demande" : "du devis")}\n\n");
            sb.Append(SageFormat.Table(aval,
                ("Document", r => TypeAval(SageFormat.ToLong(r["DO_Type"]))),
                ("N°", r => Txt(r["DO_Piece"])),
                ("Date", r => SageFormat.Date(r["DO_Date"])),
                ("Lignes reprises", r => SageFormat.ToLong(r["NbLignes"]).ToString("N0", SageFormat.Fr)),
                ("Montant HT des lignes", r => SageFormat.Euro(r["HT"]))));
            sb.AppendLine($"\n**Montant transformé : {SageFormat.Euro(aval.Sum(a => SageFormat.ToDecimal(a["HT"])))} HT** " +
                          "(lignes issues du document, à leur stade actuel)");
        }
        else if (entetes.Count > 0)
            sb.AppendLine($"\n*Aucun document n'est issu de {(c.Achat ? "cette demande" : "ce devis")} à ce jour.*");
        return sb.ToString();
    }

    // ------------------------------------------------------------------------------------------- Transformation

    [McpServerTool(Name = "sage_taux_transformation_devis")]
    [Description("Taux de transformation des devis clients en commande / livraison / facture sur une période " +
                 "d'émission : devis émis, transformés, refusés, en cours, taux en nombre et en montant, délai moyen " +
                 "de transformation. Par mois (défaut), par commercial ou par client. Tient compte des devis " +
                 "entièrement transformés, que Sage supprime, via les documents qui en sont issus.")]
    public static Task<string> TauxTransformationDevis(
        SageDatabaseRegistry registry,
        [Description("Date d'émission de début AAAA-MM-JJ (défaut : 1er janvier de l'année en cours).")] string? date_debut = null,
        [Description("Date d'émission de fin AAAA-MM-JJ (défaut : 31 décembre de l'année en cours).")] string? date_fin = null,
        [Description("Regroupement : 'mois' (défaut), 'commercial' ou 'client'.")] string? regroupement = null,
        [Description("Nombre maximum de lignes pour les regroupements par commercial ou client (défaut 30).")] int? limite = null,
        [Description("Nom de la base Sage (vide = base par défaut).")] string? base_sage = null,
        CancellationToken ct = default)
        => TauxAsync(registry, Ventes, date_debut, date_fin, regroupement, limite, base_sage, ct);

    [McpServerTool(Name = "sage_taux_transformation_demandes_achat")]
    [Description("Taux de transformation des demandes d'achat en commande / réception / facture fournisseur sur " +
                 "une période d'émission : demandes émises, transformées, refusées, en cours, taux en nombre et en " +
                 "montant, délai moyen. Par mois (défaut), par acheteur ou par fournisseur.")]
    public static Task<string> TauxTransformationDemandesAchat(
        SageDatabaseRegistry registry,
        [Description("Date d'émission de début AAAA-MM-JJ (défaut : 1er janvier de l'année en cours).")] string? date_debut = null,
        [Description("Date d'émission de fin AAAA-MM-JJ (défaut : 31 décembre de l'année en cours).")] string? date_fin = null,
        [Description("Regroupement : 'mois' (défaut), 'acheteur' ou 'fournisseur'.")] string? regroupement = null,
        [Description("Nombre maximum de lignes pour les regroupements par acheteur ou fournisseur (défaut 30).")] int? limite = null,
        [Description("Nom de la base Sage (vide = base par défaut).")] string? base_sage = null,
        CancellationToken ct = default)
        => TauxAsync(registry, Achats, date_debut, date_fin, regroupement, limite, base_sage, ct);

    private enum Issue { EnCours, Accepte, Refuse, Transforme }

    private sealed record DevisEmis(string Piece, DateTime Date, string Tiers, long CoNo, decimal Montant,
        Issue Issue, decimal MontantTransforme, int? Delai, bool Supprime);

    private static async Task<string> TauxAsync(
        SageDatabaseRegistry registry, Cote c, string? date_debut, string? date_fin, string? regroupement,
        int? limite, string? base_sage, CancellationToken ct)
    {
        var (from, to) = SagePeriod.Resolve(date_debut, date_fin);
        var n = Math.Clamp(limite ?? 30, 1, 500);
        var prms = new Dictionary<string, object?> { ["@from"] = from, ["@to"] = to };

        var entetes = await registry.QueryAsync(base_sage,
            $@"SELECT DO_Piece, DO_Date, DO_Tiers, CO_No, DO_TotalHT, DO_Statut FROM F_DOCENTETE
               WHERE DO_Domaine = {c.Domaine} AND DO_Type = {c.TypeDevis} AND DO_Date BETWEEN @from AND @to", prms, ct);
        // Date de transformation : celle de la commande quand il y en a une (DL_DateBC), sinon du BL, sinon du document.
        var aval = await registry.QueryAsync(base_sage,
            $@"SELECT DL_PieceDE, MIN(DL_DateDE) AS DateDE, MAX(CT_Num) AS Tiers, MAX(CO_No) AS CO_No,
                      SUM(DL_MontantHT) AS HT,
                      MIN(CASE WHEN DL_DateBC >= '19000101' THEN DL_DateBC
                               WHEN DL_DateBL >= '19000101' THEN DL_DateBL ELSE DO_Date END) AS DateTransfo
               FROM F_DOCLIGNE
               WHERE DO_Domaine = {c.Domaine} AND DO_Type IN ({c.TypesAval}) AND DL_PieceDE <> ''
                 AND DL_DateDE BETWEEN @from AND @to
               GROUP BY DL_PieceDE", prms, ct);

        var avalParPiece = aval.GroupBy(a => SageFormat.Text(a["DL_PieceDE"]), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        static int? Delai(IReadOnlyDictionary<string, object?> a, DateTime emis)
            => a["DateTransfo"] is DateTime t && t.Year >= 1900 ? Math.Max(0, (t - emis).Days) : null;

        var devis = new List<DevisEmis>();
        var vus = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var e in entetes)
        {
            var piece = SageFormat.Text(e["DO_Piece"]);
            if (!vus.Add(piece)) continue;
            var date = (DateTime)e["DO_Date"]!;
            var st = SageFormat.ToLong(e["DO_Statut"]);
            avalParPiece.TryGetValue(piece, out var a);
            var issue = a is not null || st == 4 ? Issue.Transforme : st == 3 ? Issue.Refuse : st == 2 ? Issue.Accepte : Issue.EnCours;
            devis.Add(new DevisEmis(piece, date, SageFormat.Text(e["DO_Tiers"]), SageFormat.ToLong(e["CO_No"]),
                SageFormat.ToDecimal(e["DO_TotalHT"]), issue,
                a is not null ? SageFormat.ToDecimal(a["HT"]) : issue == Issue.Transforme ? SageFormat.ToDecimal(e["DO_TotalHT"]) : 0,
                a is not null ? Delai(a, date) : null, false));
        }
        foreach (var (piece, a) in avalParPiece)
        {
            if (!vus.Add(piece)) continue;
            var date = (DateTime)a["DateDE"]!;
            var ht = SageFormat.ToDecimal(a["HT"]);
            devis.Add(new DevisEmis(piece, date, SageFormat.Text(a["Tiers"]), SageFormat.ToLong(a["CO_No"]), ht,
                Issue.Transforme, ht, Delai(a, date), true));
        }
        if (devis.Count == 0) return $"Aucun{(c.Achat ? "e" : "")} {c.Doc} émis{(c.Achat ? "e" : "")} {SagePeriod.Describe(from, to)}.";

        var mode = (regroupement?.Trim().ToLowerInvariant()) switch
        {
            "commercial" or "acheteur" or "collaborateur" or "vendeur" => "collab",
            "client" or "fournisseur" or "tiers" => "tiers",
            _ => "mois"
        };

        List<(string Libelle, List<DevisEmis> Devis)> groupes;
        string entete;
        if (mode == "mois")
        {
            entete = "Mois";
            groupes = devis.GroupBy(d => new DateTime(d.Date.Year, d.Date.Month, 1)).OrderBy(g => g.Key)
                .Select(g => ($"{SageFormat.MonthsFr[g.Key.Month]} {g.Key.Year}", g.ToList())).ToList();
        }
        else if (mode == "collab")
        {
            entete = c.Collab;
            var collabs = await CollaborateursAsync(registry, base_sage, ct);
            groupes = devis.GroupBy(d => d.CoNo).OrderByDescending(g => g.Sum(d => d.Montant)).Take(n)
                .Select(g => (g.Key == 0 ? "(non renseigné)" : collabs.GetValueOrDefault(g.Key, $"n° {g.Key}"), g.ToList())).ToList();
        }
        else
        {
            entete = c.Tiers;
            var top = devis.GroupBy(d => d.Tiers, StringComparer.OrdinalIgnoreCase)
                .OrderByDescending(g => g.Sum(d => d.Montant)).Take(n).ToList();
            var noms = await IntitulesAsync(registry, base_sage, top.Select(g => g.Key), ct);
            groupes = top.Select(g => ($"{g.Key} — {noms.GetValueOrDefault(g.Key, "")}".TrimEnd(' ', '—'), g.ToList())).ToList();
        }

        var lignes = groupes.Select(g => (g.Libelle, Stats: Stats.De(g.Devis))).ToList();
        var total = Stats.De(devis);

        var sb = new StringBuilder($"## Transformation des {c.Docs} {SagePeriod.Describe(from, to)}" +
                                   (mode == "mois" ? "" : $" par {entete.ToLowerInvariant()}") + "\n\n");
        sb.Append("| ").Append(entete).Append(" | Émis | Montant émis | Transformés | Montant transformé | Refusés | En cours | Taux (nb) | Taux (montant) | Délai moyen |\n");
        sb.Append("|---|---|---|---|---|---|---|---|---|---|\n");
        foreach (var (libelle, s) in lignes)
            sb.Append($"| {Txt(libelle)} | {s.Nb:N0} | {SageFormat.Euro(s.Montant)} | {s.Transformes:N0} | " +
                      $"{SageFormat.Euro(s.MontantTransforme)} | {s.Refuses:N0} | {s.EnCours:N0} | {Pct(s.TauxNb)} | " +
                      $"{Pct(s.TauxMontant)} | {(s.DelaiMoyen is double dm ? $"{dm:N0} j" : "—")} |\n");

        sb.Append($"\n**Total : {total.Nb:N0} {c.Docs} émis{c.E}{(c.Achat ? "s" : "")} pour {SageFormat.Euro(total.Montant)} HT · " +
                  $"{total.Transformes:N0} {c.Transforme}{(total.Transformes > 1 ? "s" : "")} ({Pct(total.TauxNb)} en nombre, {Pct(total.TauxMontant)} en montant) · " +
                  $"{total.Refuses:N0} refusé{c.E}{(total.Refuses > 1 ? "s" : "")} · {total.EnCours:N0} en cours");
        if (total.DelaiMoyen is double d) sb.Append($" · délai moyen {d:N0} jours (médian {total.DelaiMedian:N0})");
        sb.Append("**\n");
        if (total.Transformes + total.Refuses > 0)
        {
            sb.Append($"\nTaux sur les {c.Docs} {(c.Achat ? "closes" : "clos")} (transformé{c.E}s ou refusé{c.E}s) : " +
                      $"**{Pct((double)total.Transformes / (total.Transformes + total.Refuses))}**");
            // Peu de refus saisis : les devis perdus restent « en cours » et ce taux n'a guère de sens.
            sb.Append(total.EnCours > 0 && total.Refuses < 0.1 * total.EnCours
                ? $" — à prendre avec précaution : très peu de refus sont saisis dans Sage, les {c.Docs} non abouti{c.E}s restent « en cours ».\n"
                : ".\n");
        }
        if (mode != "mois" && groupes.Sum(g => g.Devis.Count) < devis.Count)
            sb.Append($"\n*{groupes.Count:N0} premiers {(mode == "collab" ? (c.Achat ? "acheteurs" : "commerciaux") : entete.ToLowerInvariant() + "s")} affichés, par montant émis.*\n");

        var supprimes = devis.Count(x => x.Supprime);
        if (supprimes > 0)
            sb.Append($"\n*{supprimes:N0} {c.Docs} entièrement {c.Transforme}s ont été supprimé{c.E}s par Sage : {c.Ils} sont " +
                      $"reconstitué{c.E}s depuis les documents qui en sont issus (date d'émission DL_DateDE, montant = " +
                      "lignes reprises à leur stade actuel).*\n");
        sb.Append($"\n*« En cours » inclut les {c.Docs} accepté{c.E}s non encore {c.Transforme}s. ");
        if (to >= DateTime.Today.AddMonths(-2))
            sb.Append($"Les {c.Docs} récent{c.E}s n'ont pas encore eu le temps d'aboutir : le taux de la fin de période est provisoire. ");
        sb.Append("*\n");
        return sb.ToString();
    }

    private sealed record Stats(int Nb, decimal Montant, int Transformes, decimal MontantTransforme, int Refuses,
        int EnCours, double? DelaiMoyen, double? DelaiMedian)
    {
        public double? TauxNb => Nb > 0 ? (double)Transformes / Nb : null;
        public double? TauxMontant => Montant > 0 ? (double)(Math.Min(MontantTransforme, Montant) / Montant) : null;

        public static Stats De(IReadOnlyCollection<DevisEmis> devis)
        {
            var delais = devis.Where(d => d.Delai is not null).Select(d => (double)d.Delai!.Value).OrderBy(x => x).ToList();
            double? mediane = delais.Count == 0 ? null
                : delais.Count % 2 == 1 ? delais[delais.Count / 2]
                : (delais[delais.Count / 2 - 1] + delais[delais.Count / 2]) / 2;
            return new Stats(devis.Count, devis.Sum(d => d.Montant),
                devis.Count(d => d.Issue == Issue.Transforme),
                devis.Where(d => d.Issue == Issue.Transforme).Sum(d => d.MontantTransforme),
                devis.Count(d => d.Issue == Issue.Refuse),
                devis.Count(d => d.Issue is Issue.EnCours or Issue.Accepte),
                delais.Count > 0 ? delais.Average() : null, mediane);
        }
    }

    // ------------------------------------------------------------------------------------------- Helpers

    /// <summary>Période par défaut des listes : les 12 derniers mois jusqu'à aujourd'hui.</summary>
    private static (DateTime From, DateTime To) PeriodeGlissante(string? date_debut, string? date_fin)
    {
        var to = string.IsNullOrWhiteSpace(date_fin) ? DateTime.Today : SagePeriod.ParseDate(date_fin, DateTime.Today);
        var from = string.IsNullOrWhiteSpace(date_debut) ? to.AddMonths(-12).AddDays(1) : SagePeriod.ParseDate(date_debut, DateTime.Today);
        return (from.Date, to.Date.AddDays(1).AddTicks(-1));
    }

    private static string Statut(long statut, Cote c) => statut switch
    {
        0 => "En cours",
        1 => "Confirmé",
        2 => c.Achat ? "Acceptée" : "Accepté",
        3 => c.Achat ? "Refusée" : "Refusé",
        4 => c.Achat ? "Transformée" : "Transformé",
        _ => $"Statut {statut}"
    };

    private static string TypeAval(long type) => type switch
    {
        1 => "Bon de commande",
        2 => "Préparation de livraison",
        3 => "Bon de livraison",
        6 => "Facture",
        7 => "Facture comptabilisée",
        11 => "Préparation de commande",
        12 => "Bon de commande",
        13 => "Bon de réception",
        16 => "Facture",
        17 => "Facture comptabilisée",
        _ => $"Document {type}"
    };

    private static string Pct(double? v) => v is double x ? x.ToString("P1", SageFormat.Fr) : "—";

    private static string Txt(object? v) => SageFormat.Text(v).Replace("|", "/");

    private sealed record Suite(string Libelle);

    /// <summary>Premier document issu de chaque devis de la liste (DL_PieceDE IN …), en une requête.</summary>
    private static async Task<Dictionary<string, Suite>> SuitesAsync(
        SageDatabaseRegistry registry, string? baseSage, Cote c, IReadOnlyList<string> pieces, CancellationToken ct)
    {
        var result = new Dictionary<string, Suite>(StringComparer.OrdinalIgnoreCase);
        if (pieces.Count == 0) return result;
        var prms = new Dictionary<string, object?>();
        for (var i = 0; i < pieces.Count; i++) prms[$"@p{i}"] = pieces[i];
        var rows = await registry.QueryAsync(baseSage,
            $@"SELECT DL_PieceDE, DO_Type, DO_Piece, MIN(DO_Date) AS DO_Date
               FROM F_DOCLIGNE
               WHERE DO_Domaine = {c.Domaine} AND DO_Type IN ({c.TypesAval}) AND DL_PieceDE IN ({string.Join(", ", prms.Keys)})
               GROUP BY DL_PieceDE, DO_Type, DO_Piece", prms, ct);
        foreach (var g in rows.GroupBy(r => SageFormat.Text(r["DL_PieceDE"]), StringComparer.OrdinalIgnoreCase))
        {
            var premier = g.OrderBy(r => (DateTime)r["DO_Date"]!).First();
            var autres = g.Count() - 1;
            result[g.Key] = new Suite($"{TypeAval(SageFormat.ToLong(premier["DO_Type"]))} {Txt(premier["DO_Piece"])}" +
                                      (autres > 0 ? $" (+{autres})" : ""));
        }
        return result;
    }

    private static async Task<Dictionary<string, string>> IntitulesAsync(
        SageDatabaseRegistry registry, string? baseSage, IEnumerable<string> tiers, CancellationToken ct)
    {
        var liste = tiers.Where(t => t.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).Take(500).ToList();
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (liste.Count == 0) return result;
        var prms = new Dictionary<string, object?>();
        for (var i = 0; i < liste.Count; i++) prms[$"@t{i}"] = liste[i];
        var rows = await registry.QueryAsync(baseSage,
            $"SELECT CT_Num, CT_Intitule FROM F_COMPTET WHERE CT_Num IN ({string.Join(", ", prms.Keys)})", prms, ct);
        foreach (var r in rows) result[SageFormat.Text(r["CT_Num"])] = SageFormat.Text(r["CT_Intitule"]);
        return result;
    }

    private static async Task<Dictionary<long, string>> CollaborateursAsync(
        SageDatabaseRegistry registry, string? baseSage, CancellationToken ct)
    {
        var rows = await registry.QueryAsync(baseSage,
            "SELECT CO_No, LTRIM(RTRIM(ISNULL(CO_Prenom, '') + ' ' + ISNULL(CO_Nom, ''))) AS Nom FROM F_COLLABORATEUR",
            new Dictionary<string, object?>(), ct);
        return rows.GroupBy(r => SageFormat.ToLong(r["CO_No"]))
            .ToDictionary(g => g.Key, g => SageFormat.Text(g.First()["Nom"]));
    }
}
