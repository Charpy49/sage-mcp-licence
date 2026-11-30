using System.ComponentModel;
using System.Globalization;
using System.Text;
using ModelContextProtocol.Server;
using Sage100Mcp.Data;

namespace Sage100Mcp.Tools;

/// <summary>
/// Fabrication à venir : documents internes non encore transformés en bon de fabrication — préparations
/// (DO_Type = 24) et ordres de fabrication (DO_Type = 25). Sage supprime le document quand il est transformé : tout
/// ce qui reste est donc « en cours ». Sur ces documents, le composé est la ligne AR_Ref = AR_RefCompose (quantité
/// à fabriquer) et chaque composant une ligne AR_Ref ≠ AR_RefCompose dont DL_Qte est le besoin <b>total</b> pour
/// l'ordre (et non par unité). La date prévue est DO_DateLivr de l'entête.
/// <para>
/// Stock (vérifié sur MARGOT et CRISTAL_ET_BRONZE) : <c>F_ARTSTOCK.AS_QteRes</c> inclut déjà les besoins en
/// composants de ces documents (en plus des commandes clients), et <c>AS_QteCom</c> d'un composé inclut la quantité
/// en cours de fabrication (en plus des commandes fournisseurs). Disponible = stock − réservé ; manquant = ce que
/// ni le disponible ni les quantités attendues ne couvrent.
/// </para>
/// </summary>
public sealed partial class ProductionTools
{
    [McpServerTool(Name = "sage_ordres_fabrication_en_cours")]
    [Description("Ordres de fabrication en cours : préparations et ordres de fabrication Sage pas encore " +
                 "transformés en bon de fabrication. Pour chacun : composé, quantité à fabriquer, date prévue, " +
                 "retard, nombre de composants et coût matière prévu. Regroupement possible par composé, ou par " +
                 "semaine / mois de date prévue (planning de charge). Les fabrications réalisées sont dans " +
                 "sage_fabrications.")]
    public static async Task<string> OrdresFabricationEnCours(
        SageDatabaseRegistry registry,
        [Description("Filtre sur la référence du composé (recherche partielle). Vide = tous.")] string? article = null,
        [Description("Date prévue au plus tard le AAAA-MM-JJ (vide = pas de limite ; les ordres non planifiés sont alors exclus).")] string? echeance_avant = null,
        [Description("true = uniquement les ordres dont la date prévue est dépassée.")] bool? en_retard = null,
        [Description("Présentation : 'ordre' (défaut, un ordre par ligne), 'compose', 'semaine' ou 'mois' (charge par période prévue).")] string? regroupement = null,
        [Description("Nombre maximum de lignes (défaut 50).")] int? limite = null,
        [Description("Nom de la base Sage (vide = base par défaut).")] string? base_sage = null,
        CancellationToken ct = default)
    {
        var n = Math.Clamp(limite ?? 50, 1, 1000);
        var today = DateTime.Today;
        var ordres = await ChargerOrdresAsync(registry, base_sage, article, ct);
        var total = ordres.Count;

        if (!string.IsNullOrWhiteSpace(echeance_avant))
        {
            var limiteDate = SagePeriod.ParseDate(echeance_avant, today);
            ordres = ordres.Where(o => o.Prevue is DateTime p && p <= limiteDate).ToList();
        }
        if (en_retard == true)
            ordres = ordres.Where(o => o.Retard(today) is not null).ToList();

        var portee = string.IsNullOrWhiteSpace(article) ? "" : $" (composé contenant « {article.Trim()} »)";
        if (ordres.Count == 0)
            return total == 0
                ? $"Aucune préparation ni ordre de fabrication en cours{portee}."
                : $"Aucun ordre de fabrication en cours ne correspond aux filtres{portee} ({total:N0} ordre(s) en cours au total).";

        var sb = new StringBuilder();
        var mode = (regroupement?.Trim().ToLowerInvariant()) switch
        {
            "compose" or "composé" or "article" => "compose",
            "semaine" or "hebdo" or "hebdomadaire" => "semaine",
            "mois" or "mensuel" => "mois",
            _ => "ordre"
        };

        if (mode == "ordre")
        {
            var lignes = ordres
                .OrderBy(o => o.Prevue ?? DateTime.MaxValue).ThenBy(o => o.Piece, StringComparer.Ordinal)
                .Take(n).ToList();
            sb.Append($"## Ordres de fabrication en cours{portee}\n\n");
            sb.Append(Tableau(lignes,
                ("Pièce", o => Txt(o.Piece)),
                ("Type", o => TypeDocument(o.Type)),
                ("Créé le", o => SageFormat.Date(o.Cree)),
                ("Prévu le", o => o.Prevue is DateTime p ? SageFormat.Date(p) : "non planifié"),
                ("Composé", o => Txt(o.Compose)),
                ("Désignation", o => Txt(o.Designation)),
                ("Qté", o => Qte(o.Qte)),
                ("Composants", o => o.NbComposants > 0 ? o.NbComposants.ToString("N0", SageFormat.Fr) : "—"),
                ("Coût matière prévu", o => o.CoutPrevu != 0 ? SageFormat.Euro(o.CoutPrevu) : "—"),
                ("Retard", o => o.Retard(today) is int j ? $"{j:N0} j" : "")));
            if (ordres.Count > lignes.Count)
                sb.Append($"\n*{lignes.Count:N0} premiers ordres affichés sur {ordres.Count:N0}, par date prévue.*\n");
        }
        else if (mode == "compose")
        {
            var lignes = ordres.GroupBy(o => o.Compose, StringComparer.OrdinalIgnoreCase)
                .Select(g => new
                {
                    Compose = g.Key,
                    Designation = g.Select(o => o.Designation).FirstOrDefault(d => d.Length > 0) ?? "",
                    Nb = g.Count(),
                    Qte = g.Sum(o => o.Qte),
                    Cout = g.Sum(o => o.CoutPrevu),
                    Prochaine = g.Min(o => o.Prevue),
                    Retard = g.Count(o => o.Retard(today) is not null)
                })
                .OrderByDescending(c => c.Qte).ThenByDescending(c => c.Nb).Take(n).ToList();
            sb.Append($"## Ordres de fabrication en cours par composé{portee}\n\n");
            sb.Append(Tableau(lignes,
                ("Composé", c => Txt(c.Compose)),
                ("Désignation", c => Txt(c.Designation)),
                ("Ordres", c => c.Nb.ToString("N0", SageFormat.Fr)),
                ("Qté à fabriquer", c => Qte(c.Qte)),
                ("Coût matière prévu", c => c.Cout != 0 ? SageFormat.Euro(c.Cout) : "—"),
                ("Prochaine échéance", c => c.Prochaine is DateTime p ? SageFormat.Date(p) : "non planifié"),
                ("En retard", c => c.Retard > 0 ? c.Retard.ToString("N0", SageFormat.Fr) : "")));
        }
        else
        {
            var semaine = mode == "semaine";
            DateTime Debut(DateTime d) => semaine
                ? ISOWeek.ToDateTime(ISOWeek.GetYear(d), ISOWeek.GetWeekOfYear(d), DayOfWeek.Monday)
                : new DateTime(d.Year, d.Month, 1);
            string Libelle(DateTime d) => semaine
                ? $"S{ISOWeek.GetWeekOfYear(d):00} {ISOWeek.GetYear(d)} (lun. {d:dd/MM})"
                : $"{SageFormat.MonthsFr[d.Month]} {d.Year}";

            var periodes = ordres.GroupBy(o => o.Prevue is DateTime p ? Debut(p) : (DateTime?)null)
                .OrderBy(g => g.Key ?? DateTime.MaxValue)
                .Select(g => new
                {
                    Libelle = g.Key is DateTime d ? Libelle(d) : "Non planifié",
                    Passee = g.Key is DateTime k && (semaine ? k.AddDays(7) : k.AddMonths(1)) <= today,
                    Nb = g.Count(),
                    Composes = g.Select(o => o.Compose).Distinct(StringComparer.OrdinalIgnoreCase).Count(),
                    Qte = g.Sum(o => o.Qte),
                    Cout = g.Sum(o => o.CoutPrevu),
                    Retard = g.Count(o => o.Retard(today) is not null)
                }).Take(n).ToList();
            sb.Append($"## Charge de fabrication par {(semaine ? "semaine" : "mois")} de date prévue{portee}\n\n");
            sb.Append(Tableau(periodes,
                ("Période", p => p.Passee ? $"{p.Libelle} ⚠️" : p.Libelle),
                ("Ordres", p => p.Nb.ToString("N0", SageFormat.Fr)),
                ("Composés", p => p.Composes.ToString("N0", SageFormat.Fr)),
                ("Qté à fabriquer", p => Qte(p.Qte)),
                ("Coût matière prévu", p => p.Cout != 0 ? SageFormat.Euro(p.Cout) : "—"),
                ("En retard", p => p.Retard > 0 ? p.Retard.ToString("N0", SageFormat.Fr) : "")));
            if (periodes.Any(p => p.Passee))
                sb.Append("\n*⚠️ Période échue : ordres prévus avant aujourd'hui et toujours pas transformés en bon de fabrication.*\n");
        }

        var enRetard = ordres.Count(o => o.Retard(today) is not null);
        var cout = ordres.Sum(o => o.CoutPrevu);
        sb.Append($"\n**Total : {ordres.Count:N0} ordre(s) · {Qte(ordres.Sum(o => o.Qte))} unités à fabriquer · " +
                  $"{ordres.Select(o => o.Compose).Distinct(StringComparer.OrdinalIgnoreCase).Count():N0} composés" +
                  (cout != 0 ? $" · coût matière prévu {SageFormat.Euro(cout)}" : "") +
                  $" · {enRetard:N0} en retard**\n");

        var parType = ordres.GroupBy(o => o.Type).OrderBy(g => g.Key)
            .Select(g => $"{g.Count():N0} {TypeDocument(g.Key).ToLowerInvariant()}(s)");
        sb.Append($"\n*{string.Join(", ", parType)}. Retard calculé par rapport au {SageFormat.Date(today)}.");
        var sansComposant = ordres.Count(o => o.NbComposants == 0);
        if (sansComposant > 0)
            sb.Append($" {sansComposant:N0} ordre(s) sans ligne de composant : nomenclature non éclatée dans le document.");
        sb.Append("*\n");
        return sb.ToString();
    }

    [McpServerTool(Name = "sage_ordre_fabrication_detail")]
    [Description("Détail d'une préparation, d'un ordre ou d'un bon de fabrication Sage par son numéro de pièce : " +
                 "composé(s) et quantité, composants avec quantités. Pour une préparation ou un ordre en cours, " +
                 "couverture de chaque composant par le stock (stock, disponible, commandé, manquant). Pour un bon " +
                 "de fabrication, composants consommés et coût matière.")]
    public static async Task<string> OrdreFabricationDetail(
        SageDatabaseRegistry registry,
        [Description("Numéro de pièce de la préparation, de l'ordre ou du bon de fabrication.")] string? piece = null,
        [Description("Nom de la base Sage (vide = base par défaut).")] string? base_sage = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(piece))
            return "Indiquez le numéro de pièce (paramètre `piece`). Les ordres en cours sont listés par sage_ordres_fabrication_en_cours.";
        var prms = new Dictionary<string, object?> { ["@p"] = piece.Trim() };

        var entetes = await registry.QueryAsync(base_sage,
            @"SELECT DO_Type, DO_Date, DO_DateLivr, DO_Ref, DE_No
              FROM F_DOCENTETE WHERE DO_Domaine = 2 AND DO_Type IN (24, 25, 26) AND DO_Piece = @p
              ORDER BY DO_Date DESC", prms, ct);
        if (entetes.Count == 0)
            return $"Aucune préparation, ordre ni bon de fabrication n° {piece.Trim()}.";

        var lignes = await registry.QueryAsync(base_sage,
            @"SELECT DO_Type, DO_Date, DL_Ligne, AR_Ref, AR_RefCompose, DL_Design, DL_Qte, DL_MvtStock, DL_MontantHT
              FROM F_DOCLIGNE WHERE DO_Domaine = 2 AND DO_Type IN (24, 25, 26) AND DO_Piece = @p
              ORDER BY DO_Date DESC, DL_Ligne", prms, ct);

        // Stock des composants des documents en cours seulement (un bon réalisé n'a plus de besoin à couvrir).
        var refsEnCours = lignes.Where(l => (int)SageFormat.ToLong(l["DO_Type"]) is 24 or 25)
            .Select(l => SageFormat.Text(l["AR_Ref"])).Where(r => r.Length > 0);
        var stock = await StockAsync(registry, base_sage, refsEnCours, ct);

        var sb = new StringBuilder();
        var affiches = entetes.Take(5).ToList();
        foreach (var e in affiches)
        {
            var type = (int)SageFormat.ToLong(e["DO_Type"]);
            var date = (DateTime)e["DO_Date"]!;
            var docLignes = lignes.Where(l => (int)SageFormat.ToLong(l["DO_Type"]) == type && (DateTime)l["DO_Date"]! == date).ToList();
            var enCours = type is 24 or 25;

            sb.Append($"## {TypeDocument(type)} n° {Txt(piece.Trim())} du {SageFormat.Date(date)}\n\n");
            if (enCours)
            {
                var prevue = e["DO_DateLivr"] is DateTime p && p.Year >= 1900 ? p : (DateTime?)null;
                sb.Append($"- **Date prévue :** {(prevue is DateTime d ? SageFormat.Date(d) : "non planifiée")}");
                if (prevue is DateTime dp && dp < DateTime.Today) sb.Append($" — **en retard de {(DateTime.Today - dp).Days:N0} jours**");
                sb.Append('\n');
            }
            var refDoc = SageFormat.Text(e["DO_Ref"]);
            if (refDoc.Length > 0) sb.Append($"- **Référence :** {Txt(refDoc)}\n");
            if (SageFormat.ToLong(e["DE_No"]) is var depot and not 0) sb.Append($"- **Dépôt :** {depot}\n");
            if (docLignes.Count == 0) sb.Append("\n*Document sans aucune ligne.*\n");

            foreach (var g in docLignes.GroupBy(l => SageFormat.Text(l["AR_RefCompose"]), StringComparer.OrdinalIgnoreCase))
            {
                var compose = g.Key;
                if (compose.Length == 0)
                {
                    sb.Append("\n### Lignes hors nomenclature\n\n");
                    sb.Append(Tableau(g.ToList(),
                        ("Article", l => Txt(l["AR_Ref"])), ("Désignation", l => Txt(l["DL_Design"])),
                        ("Qté", l => Qte(SageFormat.ToDecimal(l["DL_Qte"]))),
                        ("Montant", l => SageFormat.Euro(l["DL_MontantHT"]))));
                    continue;
                }

                var ligneCompose = g.Where(l => string.Equals(SageFormat.Text(l["AR_Ref"]), compose, StringComparison.OrdinalIgnoreCase)).ToList();
                var composants = g.Except(ligneCompose).ToList();
                if (!enCours)
                {
                    ligneCompose = ligneCompose.Where(l => SageFormat.ToLong(l["DL_MvtStock"]) == 1).ToList();
                    composants = g.Where(l => !string.Equals(SageFormat.Text(l["AR_Ref"]), compose, StringComparison.OrdinalIgnoreCase)
                                              && SageFormat.ToLong(l["DL_MvtStock"]) == 3).ToList();
                }
                var qteCompose = ligneCompose.Sum(l => SageFormat.ToDecimal(l["DL_Qte"]));
                var design = ligneCompose.Select(l => SageFormat.Text(l["DL_Design"])).FirstOrDefault(d => d.Length > 0) ?? "";

                sb.Append($"\n### {Txt(compose)}{(design.Length > 0 ? $" — {Txt(design)}" : "")}\n\n");
                sb.Append(enCours
                    ? $"Quantité à fabriquer : **{Qte(qteCompose)}**\n\n"
                    : qteCompose > 0 ? $"Quantité fabriquée : **{Qte(qteCompose)}**\n\n"
                                     : "Quantité fabriquée : *non déclarée sur le bon* (voir sage_fabrications pour l'estimation)\n\n");

                if (composants.Count == 0)
                {
                    sb.Append("*Aucune ligne de composant : la nomenclature n'est pas éclatée dans ce document.*\n");
                    continue;
                }

                if (enCours)
                {
                    var cout = composants.Sum(l => SageFormat.ToDecimal(l["DL_MontantHT"]));
                    var colonnes = new List<(string, Func<IReadOnlyDictionary<string, object?>, string>)>
                    {
                        ("Composant", l => Txt(l["AR_Ref"])),
                        ("Désignation", l => Txt(l["DL_Design"])),
                        ("Qté prévue", l => Qte(SageFormat.ToDecimal(l["DL_Qte"]))),
                        ("Qté / unité", l => qteCompose > 0 ? Qte(Math.Round(SageFormat.ToDecimal(l["DL_Qte"]) / qteCompose, 4)) : "—"),
                        ("Stock", l => Qte(Stock(stock, l).Sto)),
                        ("Disponible", l => Qte(Stock(stock, l).Disponible)),
                        ("Commandé", l => Stock(stock, l).Com != 0 ? Qte(Stock(stock, l).Com) : ""),
                        ("Manquant", l => Stock(stock, l).Manquant > 0 ? $"**{Qte(Stock(stock, l).Manquant)}**" : "")
                    };
                    if (cout != 0) colonnes.Add(("Coût prévu", l => SageFormat.Euro(l["DL_MontantHT"])));
                    sb.Append(Tableau(composants, [.. colonnes]));
                    var manquants = composants.Count(l => Stock(stock, l).Manquant > 0);
                    sb.Append($"\n**{composants.Count:N0} composants" +
                              (cout != 0 ? $" · coût matière prévu {SageFormat.Euro(cout)}" : "") +
                              $" · {manquants:N0} en manque**\n");
                }
                else
                {
                    // Un même composant peut être sorti en plusieurs lignes : une ligne par composant.
                    var consommes = composants.GroupBy(l => SageFormat.Text(l["AR_Ref"]), StringComparer.OrdinalIgnoreCase)
                        .Select(c => new
                        {
                            Ref = c.Key,
                            Design = c.Select(l => SageFormat.Text(l["DL_Design"])).FirstOrDefault(d => d.Length > 0) ?? "",
                            Qte = c.Sum(l => SageFormat.ToDecimal(l["DL_Qte"])),
                            Montant = c.Sum(l => SageFormat.ToDecimal(l["DL_MontantHT"])),
                            Lignes = c.Count()
                        }).ToList();
                    sb.Append(Tableau(consommes,
                        ("Composant", c => Txt(c.Ref)),
                        ("Désignation", c => Txt(c.Design)),
                        ("Qté consommée", c => Qte(c.Qte) + (c.Lignes > 1 ? $" ({c.Lignes} lignes)" : "")),
                        ("Qté / unité", c => qteCompose > 0 ? Qte(Math.Round(c.Qte / qteCompose, 4)) : "—"),
                        ("Coût (CMUP)", c => SageFormat.Euro(c.Montant))));
                    var cout = consommes.Sum(c => c.Montant);
                    sb.Append($"\n**{consommes.Count:N0} composants · coût matière {SageFormat.Euro(cout)}" +
                              (qteCompose > 0 ? $" · {SageFormat.Euro(cout / qteCompose)} par unité" : "") + "**\n");
                }
            }
            sb.Append('\n');
        }

        if (affiches.Any(e => (int)SageFormat.ToLong(e["DO_Type"]) is 24 or 25))
            sb.Append("*Disponible = stock − réservé, tous dépôts ; le réservé inclut déjà les besoins de cet ordre et des " +
                      "autres ordres et commandes clients. Manquant = besoin que ni le disponible ni les quantités " +
                      "commandées ne couvrent.*\n");
        if (entetes.Count > affiches.Count)
            sb.Append($"\n*{entetes.Count:N0} documents portent ce numéro (numéros réutilisés) : les 5 plus récents sont affichés.*\n");
        return sb.ToString();
    }

    [McpServerTool(Name = "sage_besoins_composants")]
    [Description("Besoins en composants des préparations et ordres de fabrication en cours, confrontés au stock : " +
                 "besoin total, première échéance, stock, réservé, commandé, disponible et quantité manquante. " +
                 "Sert à repérer les ruptures qui bloqueront la fabrication et à préparer les achats.")]
    public static async Task<string> BesoinsComposants(
        SageDatabaseRegistry registry,
        [Description("Filtre sur la référence ou la désignation du composant (recherche partielle). Vide = tous.")] string? composant = null,
        [Description("Ne compter que les ordres prévus au plus tard le AAAA-MM-JJ (vide = tous les ordres en cours).")] string? echeance_avant = null,
        [Description("true = uniquement les composants en manque (besoin non couvert par le stock ni les commandes).")] bool? manquants_seulement = null,
        [Description("Nombre maximum de composants (défaut 50).")] int? top = null,
        [Description("Nom de la base Sage (vide = base par défaut).")] string? base_sage = null,
        CancellationToken ct = default)
    {
        var n = Math.Clamp(top ?? 50, 1, 1000);
        var prms = new Dictionary<string, object?>();
        var filtre = "";
        if (!string.IsNullOrWhiteSpace(composant))
        {
            filtre = " AND (AR_Ref LIKE @c OR DL_Design LIKE @c)";
            prms["@c"] = $"%{composant.Trim()}%";
        }

        var lignes = await registry.QueryAsync(base_sage,
            $@"SELECT DO_Type, DO_Piece, AR_Ref, MAX(DL_Design) AS Design, SUM(DL_Qte) AS Besoin,
                      SUM(DL_MontantHT) AS Montant
               FROM F_DOCLIGNE
               WHERE DO_Domaine = 2 AND DO_Type IN (24, 25) AND AR_RefCompose <> '' AND AR_Ref <> AR_RefCompose{filtre}
               GROUP BY DO_Type, DO_Piece, AR_Ref", prms, ct);
        if (lignes.Count == 0)
            return "Aucun besoin en composant : pas de préparation ni d'ordre de fabrication en cours" +
                   (string.IsNullOrWhiteSpace(composant) ? " avec composants." : $" utilisant un composant contenant « {composant.Trim()} ».");

        var entetes = await EntetesOrdresAsync(registry, base_sage, ct);
        DateTime? limiteDate = string.IsNullOrWhiteSpace(echeance_avant) ? null : SagePeriod.ParseDate(echeance_avant, DateTime.Today);

        var besoins = lignes
            .Select(l => new
            {
                Ref = SageFormat.Text(l["AR_Ref"]),
                Design = SageFormat.Text(l["Design"]),
                Besoin = SageFormat.ToDecimal(l["Besoin"]),
                Montant = SageFormat.ToDecimal(l["Montant"]),
                Prevue = entetes.GetValueOrDefault(((int)SageFormat.ToLong(l["DO_Type"]), SageFormat.Text(l["DO_Piece"]))).Prevue
            })
            .Where(l => l.Ref.Length > 0 && (limiteDate is null || (l.Prevue is DateTime p && p <= limiteDate)))
            .GroupBy(l => l.Ref, StringComparer.OrdinalIgnoreCase)
            .Select(g => new
            {
                Ref = g.Key,
                Design = g.Select(l => l.Design).FirstOrDefault(d => d.Length > 0) ?? "",
                Ordres = g.Count(),
                Besoin = g.Sum(l => l.Besoin),
                Montant = g.Sum(l => l.Montant),
                Premiere = g.Min(l => l.Prevue)
            }).ToList();
        if (besoins.Count == 0)
            return $"Aucun ordre de fabrication en cours prévu au plus tard le {SageFormat.Date(limiteDate)}.";

        var stock = await StockAsync(registry, base_sage, besoins.Select(b => b.Ref), ct);
        var lignesStock = besoins.Select(b => new { b.Ref, b.Design, b.Ordres, b.Besoin, b.Montant, b.Premiere,
                                                     S = stock.GetValueOrDefault(b.Ref) ?? StockArticle.Vide }).ToList();
        var enManque = lignesStock.Count(l => l.S.Manquant > 0);
        var tension = lignesStock.Count(l => l.S.Manquant <= 0 && l.S.Disponible < 0);

        var affiches = lignesStock.Where(l => manquants_seulement != true || l.S.Manquant > 0)
            .OrderByDescending(l => l.S.Manquant).ThenBy(l => l.S.Disponible).ThenByDescending(l => l.Besoin)
            .Take(n).ToList();
        if (affiches.Count == 0)
            return $"Aucun composant en manque sur les {besoins.Count:N0} composants des ordres de fabrication en cours.";

        var sb = new StringBuilder();
        sb.Append("## Besoins en composants des ordres de fabrication en cours" +
                  (limiteDate is DateTime ld ? $" (prévus au plus tard le {SageFormat.Date(ld)})" : "") + "\n\n");
        sb.Append(Tableau(affiches,
            ("Composant", l => Txt(l.Ref)),
            ("Désignation", l => Txt(l.Design)),
            ("Ordres", l => l.Ordres.ToString("N0", SageFormat.Fr)),
            ("Besoin OF", l => Qte(l.Besoin)),
            ("1re échéance", l => l.Premiere is DateTime p ? SageFormat.Date(p) : "non planifié"),
            ("Stock", l => Qte(l.S.Sto)),
            ("Réservé (total)", l => Qte(l.S.Res)),
            ("Commandé", l => l.S.Com != 0 ? Qte(l.S.Com) : ""),
            ("Disponible", l => Qte(l.S.Disponible)),
            ("Manquant", l => l.S.Manquant > 0 ? $"**{Qte(l.S.Manquant)}**" : "")));
        var valeur = lignesStock.Sum(l => l.Montant);
        sb.Append($"\n**{besoins.Count:N0} composants nécessaires · {enManque:N0} en manque · {tension:N0} en tension " +
                  $"(disponible négatif mais couvert par les commandes)" +
                  (valeur != 0 ? $" · valeur des besoins {SageFormat.Euro(valeur)}" : "") + "**\n");
        if (affiches.Count < lignesStock.Count && manquants_seulement != true)
            sb.Append($"\n*{affiches.Count:N0} composants affichés sur {lignesStock.Count:N0}, les manquants d'abord.*\n");
        sb.Append("\n*Stock tous dépôts. Réservé = besoins de tous les ordres de fabrication et commandes clients ; " +
                  "Disponible = stock − réservé ; Commandé = commandes fournisseurs (et fabrications en cours pour un " +
                  "composant lui-même fabriqué) ; Manquant = −(disponible + commandé) quand c'est positif.");
        if (limiteDate is not null)
            sb.Append(" Le filtre d'échéance ne porte que sur la colonne Besoin OF : le réservé et le disponible restent ceux de Sage, tous ordres confondus.");
        sb.Append("*\n");
        return sb.ToString();
    }

    [McpServerTool(Name = "sage_nomenclature")]
    [Description("Nomenclature déclarée d'un article fabriqué (fiche nomenclature Sage, F_NOMENCLAT), éclatée sur " +
                 "plusieurs niveaux : composants, quantité par unité et pour la quantité demandée, stock et " +
                 "disponible. Indique combien d'unités peuvent être fabriquées avec le stock disponible et quel " +
                 "composant limite. Pour la consommation réellement constatée dans les bons, voir " +
                 "sage_nomenclature_constatee.")]
    public static async Task<string> Nomenclature(
        SageDatabaseRegistry registry,
        [Description("Référence exacte de l'article fabriqué (composé).")] string? article = null,
        [Description("Quantité à fabriquer pour le calcul des besoins (défaut 1).")] decimal? quantite = null,
        [Description("Nombre de niveaux à éclater (défaut 5, 1 = composants directs seulement).")] int? niveaux = null,
        [Description("Nom de la base Sage (vide = base par défaut).")] string? base_sage = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(article))
            return "Indiquez la référence de l'article fabriqué (paramètre `article`).";
        var reference = article.Trim();
        var qteDemandee = quantite is > 0 ? quantite.Value : 1m;
        var maxNiveaux = Math.Clamp(niveaux ?? 5, 1, 10);

        // Éclatement niveau par niveau ; chaque composé n'est éclaté qu'une fois (garde contre les cycles).
        var parCompose = new Dictionary<string, List<LienNomenclature>>(StringComparer.OrdinalIgnoreCase);
        var aEclater = new List<string> { reference };
        for (var niveau = 1; niveau <= maxNiveaux && aEclater.Count > 0; niveau++)
        {
            var prms = new Dictionary<string, object?>();
            for (var i = 0; i < aEclater.Count && i < 500; i++) prms[$"@a{i}"] = aEclater[i];
            var rows = await registry.QueryAsync(base_sage,
                $@"SELECT AR_Ref, NO_RefDet, MIN(NO_Qte) AS QteMin, MAX(NO_Qte) AS QteMax, MAX(NO_Type) AS Fixe,
                          MIN(NO_Ordre) AS Ordre, MAX(NO_Commentaire) AS Commentaire
                   FROM F_NOMENCLAT WHERE AR_Ref IN ({string.Join(", ", prms.Keys)})
                   GROUP BY AR_Ref, NO_RefDet", prms, ct);
            foreach (var g in rows.GroupBy(r => SageFormat.Text(r["AR_Ref"]), StringComparer.OrdinalIgnoreCase))
                parCompose[g.Key] = g.OrderBy(r => SageFormat.ToLong(r["Ordre"]))
                    .Select(r => new LienNomenclature(SageFormat.Text(r["NO_RefDet"]),
                        SageFormat.ToDecimal(r["QteMin"]), SageFormat.ToDecimal(r["QteMax"]),
                        SageFormat.ToLong(r["Fixe"]) == 1, SageFormat.Text(r["Commentaire"])))
                    .ToList();
            aEclater = rows.Select(r => SageFormat.Text(r["NO_RefDet"]))
                .Where(r => r.Length > 0 && !parCompose.ContainsKey(r))
                .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        }

        if (!parCompose.TryGetValue(reference, out var directs) || directs.Count == 0)
            return await SansNomenclatureAsync(registry, base_sage, reference, ct);

        // Aplatissement en arbre (parcours en profondeur), quantités cumulées depuis le haut.
        var arbre = new List<NoeudNomenclature>();
        void Parcourir(string compose, decimal qteParent, int niveau, HashSet<string> chemin)
        {
            foreach (var lien in parCompose.GetValueOrDefault(compose) ?? [])
            {
                var qteTotale = lien.Fixe ? lien.QteMax : lien.QteMax * qteParent;
                var eclate = parCompose.ContainsKey(lien.Ref) && niveau < maxNiveaux && !chemin.Contains(lien.Ref);
                arbre.Add(new NoeudNomenclature(niveau, lien, qteTotale, eclate));
                if (eclate)
                {
                    chemin.Add(lien.Ref);
                    Parcourir(lien.Ref, qteTotale, niveau + 1, chemin);
                    chemin.Remove(lien.Ref);
                }
            }
        }
        Parcourir(reference, qteDemandee, 1, new HashSet<string>(StringComparer.OrdinalIgnoreCase) { reference });

        var refs = arbre.Select(a => a.Lien.Ref).Append(reference).ToList();
        var designations = await DesignationsAsync(registry, base_sage, refs, ct);
        var stock = await StockAsync(registry, base_sage, refs, ct);
        StockArticle S(string r) => stock.GetValueOrDefault(r) ?? StockArticle.Vide;

        var sb = new StringBuilder();
        var designation = designations.GetValueOrDefault(reference, "");
        sb.Append($"## Nomenclature de {Txt(reference)}{(designation.Length > 0 ? $" — {Txt(designation)}" : "")}\n\n");
        sb.Append($"Quantité calculée : **{Qte(qteDemandee)}** · stock du composé {Qte(S(reference).Sto)}, " +
                  $"disponible {Qte(S(reference).Disponible)}" +
                  (S(reference).Com != 0 ? $", en commande / fabrication {Qte(S(reference).Com)}" : "") + "\n\n");
        var gammes = arbre.Any(a => a.Lien.QteMin != a.Lien.QteMax);
        var fixes = arbre.Any(a => a.Lien.Fixe);
        sb.Append(Tableau(arbre,
            ("Niv.", a => a.Niveau.ToString(CultureInfo.InvariantCulture)),
            ("Composant", a => $"{new string('·', (a.Niveau - 1) * 2)}{(a.Niveau > 1 ? " " : "")}{Txt(a.Lien.Ref)}{(a.Eclate ? " ▸" : "")}"),
            ("Désignation", a => Txt(designations.GetValueOrDefault(a.Lien.Ref, a.Lien.Commentaire))),
            ("Qté / unité", a => (a.Lien.QteMin == a.Lien.QteMax ? Qte(a.Lien.QteMax) : $"{Qte(a.Lien.QteMin)} à {Qte(a.Lien.QteMax)}") + (a.Lien.Fixe ? " (fixe)" : "")),
            ($"Qté pour {Qte(qteDemandee)}", a => Qte(a.QteTotale)),
            ("Stock", a => Qte(S(a.Lien.Ref).Sto)),
            ("Disponible", a => Qte(S(a.Lien.Ref).Disponible)),
            ("Couvert", a => a.Eclate ? "" : S(a.Lien.Ref).Disponible >= a.QteTotale ? "✅" : "❌")));

        // Capacité : composants directs à quantité proportionnelle, limités par le disponible.
        var capacites = directs.Where(l => !l.Fixe && l.QteMax > 0)
            .Select(l => new { l.Ref, Capacite = Math.Floor(Math.Max(0, S(l.Ref).Disponible) / l.QteMax) })
            .OrderBy(c => c.Capacite).ToList();
        if (capacites.Count > 0)
        {
            var limitant = capacites[0];
            sb.Append($"\n**Fabricable avec le disponible des composants directs : {Qte(limitant.Capacite)} unité(s)** " +
                      $"— composant limitant : `{Txt(limitant.Ref)}`" +
                      (designations.GetValueOrDefault(limitant.Ref, "") is { Length: > 0 } dl ? $" ({Txt(dl)})" : "") + "\n");
        }
        var nonCouverts = arbre.Count(a => !a.Eclate && S(a.Lien.Ref).Disponible < a.QteTotale);
        sb.Append($"\n**{arbre.Count:N0} lignes sur {arbre.Max(a => a.Niveau)} niveau(x) · {nonCouverts:N0} composant(s) " +
                  $"non couverts par le disponible pour {Qte(qteDemandee)} unité(s)**\n");
        sb.Append("\n*▸ = sous-ensemble éclaté au niveau suivant. Disponible = stock − réservé, tous dépôts. " +
                  "La couverture est vérifiée composant par composant, sans cumuler un même composant présent à plusieurs niveaux.");
        if (gammes) sb.Append(" Quantité variable selon la gamme : le calcul retient la plus forte.");
        if (fixes) sb.Append(" Quantité fixe : indépendante de la quantité fabriquée.");
        sb.Append("*\n");
        return sb.ToString();
    }

    // ---------------------------------------------------------------------------------------------------------

    private sealed record OrdreFab(int Type, string Piece, DateTime Cree, DateTime? Prevue, string Compose,
        string Designation, decimal Qte, int NbComposants, decimal CoutPrevu)
    {
        public int? Retard(DateTime today) => Prevue is DateTime p && p < today ? (today - p).Days : null;
    }

    private sealed record LienNomenclature(string Ref, decimal QteMin, decimal QteMax, bool Fixe, string Commentaire);

    private sealed record NoeudNomenclature(int Niveau, LienNomenclature Lien, decimal QteTotale, bool Eclate);

    private sealed record StockArticle(decimal Sto, decimal Res, decimal Com)
    {
        public static readonly StockArticle Vide = new(0, 0, 0);
        public decimal Disponible => Sto - Res;
        public decimal Manquant => Math.Max(0, -(Disponible + Com));
    }

    private static string TypeDocument(int type) => type switch
    {
        24 => "Préparation",
        25 => "Ordre de fabrication",
        26 => "Bon de fabrication",
        _ => $"Document {type}"
    };

    /// <summary>
    /// Préparations et ordres en cours, une ligne par (document, composé). Lignes et entêtes sont lus séparément et
    /// recoupés en C# : la jointure F_DOCENTETE ⋈ F_DOCLIGNE sur DO_Piece fait dégénérer le plan.
    /// </summary>
    private static async Task<List<OrdreFab>> ChargerOrdresAsync(
        SageDatabaseRegistry registry, string? baseSage, string? article, CancellationToken ct)
    {
        var prms = new Dictionary<string, object?>();
        var filtre = "";
        if (!string.IsNullOrWhiteSpace(article))
        {
            filtre = " AND AR_RefCompose LIKE @compose";
            prms["@compose"] = $"%{article.Trim()}%";
        }
        var lignes = await registry.QueryAsync(baseSage,
            $@"SELECT DO_Type, DO_Piece, AR_RefCompose AS Compose,
                      SUM(CASE WHEN AR_Ref = AR_RefCompose THEN DL_Qte ELSE 0 END) AS Qte,
                      MAX(CASE WHEN AR_Ref = AR_RefCompose THEN DL_Design END) AS Design,
                      SUM(CASE WHEN AR_Ref <> AR_RefCompose THEN 1 ELSE 0 END) AS NbComposants,
                      SUM(CASE WHEN AR_Ref <> AR_RefCompose THEN DL_MontantHT ELSE 0 END) AS CoutPrevu
               FROM F_DOCLIGNE
               WHERE DO_Domaine = 2 AND DO_Type IN (24, 25) AND AR_RefCompose <> ''{filtre}
               GROUP BY DO_Type, DO_Piece, AR_RefCompose", prms, ct);
        if (lignes.Count == 0) return [];

        var entetes = await EntetesOrdresAsync(registry, baseSage, ct);
        return lignes.Select(l =>
        {
            var type = (int)SageFormat.ToLong(l["DO_Type"]);
            var piece = SageFormat.Text(l["DO_Piece"]);
            var (cree, prevue) = entetes.GetValueOrDefault((type, piece));
            return new OrdreFab(type, piece, cree, prevue, SageFormat.Text(l["Compose"]), SageFormat.Text(l["Design"]),
                SageFormat.ToDecimal(l["Qte"]), (int)SageFormat.ToLong(l["NbComposants"]), SageFormat.ToDecimal(l["CoutPrevu"]));
        }).ToList();
    }

    /// <summary>Entêtes des préparations et ordres en cours : (type, pièce) → (date de création, date prévue).</summary>
    private static async Task<Dictionary<(int, string), (DateTime Cree, DateTime? Prevue)>> EntetesOrdresAsync(
        SageDatabaseRegistry registry, string? baseSage, CancellationToken ct)
    {
        var rows = await registry.QueryAsync(baseSage,
            "SELECT DO_Type, DO_Piece, DO_Date, DO_DateLivr FROM F_DOCENTETE WHERE DO_Domaine = 2 AND DO_Type IN (24, 25)",
            new Dictionary<string, object?>(), ct);
        var result = new Dictionary<(int, string), (DateTime, DateTime?)>();
        foreach (var r in rows)
            result.TryAdd(((int)SageFormat.ToLong(r["DO_Type"]), SageFormat.Text(r["DO_Piece"])),
                ((DateTime)r["DO_Date"]!, r["DO_DateLivr"] is DateTime d && d.Year >= 1900 ? d : null));
        return result;
    }

    /// <summary>Stock tous dépôts (F_ARTSTOCK) d'une liste d'articles, par paquets de 500 références.</summary>
    private static async Task<Dictionary<string, StockArticle>> StockAsync(
        SageDatabaseRegistry registry, string? baseSage, IEnumerable<string> refs, CancellationToken ct)
    {
        var result = new Dictionary<string, StockArticle>(StringComparer.OrdinalIgnoreCase);
        var liste = refs.Where(r => r.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        foreach (var paquet in liste.Chunk(500))
        {
            var prms = new Dictionary<string, object?>();
            for (var i = 0; i < paquet.Length; i++) prms[$"@r{i}"] = paquet[i];
            var rows = await registry.QueryAsync(baseSage,
                $@"SELECT AR_Ref, SUM(AS_QteSto) AS Sto, SUM(AS_QteRes) AS Res, SUM(AS_QteCom) AS Com
                   FROM F_ARTSTOCK WHERE AR_Ref IN ({string.Join(", ", prms.Keys)}) GROUP BY AR_Ref", prms, ct);
            foreach (var r in rows)
                result[SageFormat.Text(r["AR_Ref"])] = new StockArticle(
                    SageFormat.ToDecimal(r["Sto"]), SageFormat.ToDecimal(r["Res"]), SageFormat.ToDecimal(r["Com"]));
        }
        return result;
    }

    private static StockArticle Stock(Dictionary<string, StockArticle> stock, IReadOnlyDictionary<string, object?> ligne)
        => stock.GetValueOrDefault(SageFormat.Text(ligne["AR_Ref"])) ?? StockArticle.Vide;

    /// <summary>Message pour un article sans nomenclature déclarée : renvoi vers la nomenclature constatée ou suggestions.</summary>
    private static async Task<string> SansNomenclatureAsync(
        SageDatabaseRegistry registry, string? baseSage, string reference, CancellationToken ct)
    {
        var prms = new Dictionary<string, object?> { ["@ref"] = reference, ["@x"] = $"%{reference}%" };
        var etat = await registry.QueryAsync(baseSage,
            @"SELECT (SELECT COUNT(*) FROM F_NOMENCLAT) AS NbNomenclat,
                     (SELECT COUNT(*) FROM F_DOCLIGNE WHERE DO_Domaine = 2 AND DO_Type = 26 AND AR_RefCompose = @ref) AS NbBons",
            prms, ct);
        var nbNomenclat = SageFormat.ToLong(etat[0]["NbNomenclat"]);
        var nbBons = SageFormat.ToLong(etat[0]["NbBons"]);

        var sb = new StringBuilder($"Aucune nomenclature déclarée pour l'article {reference}.");
        if (nbNomenclat == 0)
            sb.Append(" Aucune nomenclature n'est saisie dans ce dossier (fiches nomenclatures vides).");
        if (nbBons > 0)
            sb.Append($" L'article figure dans des bons de fabrication : sage_nomenclature_constatee reconstitue sa nomenclature réelle.");
        if (nbNomenclat > 0)
        {
            var rows = await registry.QueryAsync(baseSage,
                @"SELECT TOP (10) n.AR_Ref, MAX(a.AR_Design) AS Design, COUNT(DISTINCT n.NO_RefDet) AS Nb
                  FROM F_NOMENCLAT n LEFT JOIN F_ARTICLE a ON a.AR_Ref = n.AR_Ref
                  WHERE n.AR_Ref LIKE @x OR a.AR_Design LIKE @x
                  GROUP BY n.AR_Ref ORDER BY n.AR_Ref", prms, ct);
            if (rows.Count > 0)
                sb.Append("\n\nArticles à nomenclature approchants : " + string.Join(", ", rows.Select(r =>
                {
                    var d = SageFormat.Text(r["Design"]);
                    return $"`{SageFormat.Text(r["AR_Ref"])}`{(d.Length > 0 ? $" ({Txt(d)})" : "")} — {SageFormat.ToLong(r["Nb"])} composants";
                })) + ".");
        }
        return sb.ToString();
    }
}
