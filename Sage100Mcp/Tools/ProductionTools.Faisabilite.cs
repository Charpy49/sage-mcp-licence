using System.ComponentModel;
using System.Globalization;
using System.Text;
using ModelContextProtocol.Server;
using Sage100Mcp.Data;

namespace Sage100Mcp.Tools;

/// <summary>
/// Nomenclatures éclatées et faisabilité d'une fabrication au regard du stock.
/// <para>
/// Source d'une nomenclature : F_NOMENCLAT si elle y est saisie, sinon reconstitution depuis les derniers documents de
/// fabrication (préparations, ordres, bons) qui déclarent la quantité du composé — beaucoup de dossiers fabriquent
/// sans fiche nomenclature (cas constaté sur deux bases réelles).
/// </para>
/// <para>
/// Gammes : un composant est identifié par (référence, énuméré 1, énuméré 2). Dans F_NOMENCLAT, AG_No1/AG_No2 sont les
/// énumérés du <b>composant</b> et AG_No1Comp/AG_No2Comp ceux du <b>composé</b> : un kit de 6 tailles est donc fait de
/// 6 lignes de même NO_RefDet qui s'<b>additionnent</b>. Le stock d'un énuméré est dans F_GAMSTOCK, pas F_ARTSTOCK.
/// </para>
/// <para>
/// Ordre servi en partie : les composants déjà sortis passent dans un bon (26) de <b>même numéro</b> et même composé, qui
/// ne déclare pas de quantité fabriquée ; la préparation garde la ligne du composé et les seuls composants restant à
/// sortir. Une préparation sans composant est donc le plus souvent un ordre entièrement servi. Vérifié sur
/// deux bases réelles (de la moitié à neuf préparations sur dix) : aucun de ces bons ne déclare de quantité.
/// </para>
/// </summary>
public sealed partial class ProductionTools
{
    private const int NiveauxMax = 10;
    private const int DocumentsConstates = 10;
    private const long CapaciteMax = 1_000_000;
    /// <summary>Écart maximal entre une préparation et son bon de même numéro (les numéros sont réutilisés).</summary>
    private const int JoursLienBon = 365;

    [McpServerTool(Name = "sage_faisabilite_fabrication")]
    [Description("A-t-on le stock nécessaire pour fabriquer un article à nomenclature ? Pour un article et une " +
                 "quantité, ou pour un ordre / une préparation de fabrication existants (paramètre piece) : verdict, " +
                 "quantité maximale fabricable, composant limitant, besoin / stock / disponible / manquant de chaque " +
                 "composant, puis liste à approvisionner avec fournisseur, délai et prix. Calcul multi-niveaux : un " +
                 "sous-ensemble manquant est lui-même éclaté en composants, et le stock d'un composant commun n'est " +
                 "compté qu'une fois. Sans nomenclature saisie dans Sage, elle est reconstituée depuis les derniers " +
                 "ordres et bons de fabrication (signalé dans la réponse).")]
    public static async Task<string> FaisabiliteFabrication(
        SageDatabaseRegistry registry,
        [Description("Référence exacte de l'article à fabriquer. Inutile si `piece` est renseigné.")] string? article = null,
        [Description("Quantité à fabriquer (défaut 1). Ignorée si `piece` est renseigné.")] decimal? quantite = null,
        [Description("Numéro d'un ordre ou d'une préparation de fabrication en cours : vérifie si cet OF peut être lancé.")] string? piece = null,
        [Description("Limiter le stock à un dépôt (nom, recherche partielle). Vide = tous dépôts.")] string? depot = null,
        [Description("Nom de la base Sage (vide = base par défaut).")] string? base_sage = null,
        CancellationToken ct = default)
    {
        var parPiece = !string.IsNullOrWhiteSpace(piece);
        if (!parPiece && string.IsNullOrWhiteSpace(article))
            return "Indiquez l'article à fabriquer (`article`, et `quantite`) ou le numéro d'un ordre de fabrication (`piece`).";

        List<int>? depots = null;
        var nomDepot = "tous dépôts";
        if (!string.IsNullOrWhiteSpace(depot))
        {
            var trouves = await registry.QueryAsync(base_sage, "SELECT DE_No, DE_Intitule FROM F_DEPOT ORDER BY DE_No", null, ct);
            var retenus = trouves.Where(d => SageFormat.Text(d["DE_Intitule"]).Contains(depot.Trim(), StringComparison.OrdinalIgnoreCase)).ToList();
            if (retenus.Count == 0)
                return $"Aucun dépôt contenant « {depot.Trim()} ». Dépôts : {string.Join(", ", trouves.Select(d => Txt(d["DE_Intitule"])))}.";
            depots = retenus.Select(d => (int)SageFormat.ToLong(d["DE_No"])).ToList();
            nomDepot = "dépôt " + string.Join(", ", retenus.Select(d => Txt(d["DE_Intitule"])));
        }

        // Besoins de premier niveau : lignes de l'OF, ou nomenclature de l'article.
        var composes = new List<(CleArticle Cle, decimal Qte)>();
        var besoinsOf = new List<(CleArticle Cle, decimal Qte)>();
        // Réservations déjà posées dans Sage par cet OF : à lui rendre, sinon son besoin serait compté deux fois.
        var reservations = new Dictionary<CleArticle, decimal>();
        var composesSansLigne = new List<(CleArticle Cle, decimal Qte)>();
        var dejaSortis = new List<(string Compose, CleArticle Cle, decimal Qte)>();
        var composesServis = new List<CleArticle>();
        if (parPiece)
        {
            var lignes = await registry.QueryAsync(base_sage,
                @"SELECT DO_Type, DO_Date, AR_RefCompose, AR_Ref, AG_No1, AG_No2, DE_No, DL_MvtStock, SUM(DL_Qte) AS Qte
                  FROM F_DOCLIGNE
                  WHERE DO_Domaine = 2 AND DO_Type IN (24, 25, 26) AND DO_Piece = @p AND AR_RefCompose <> '' AND AR_Ref <> ''
                  GROUP BY DO_Type, DO_Date, AR_RefCompose, AR_Ref, AG_No1, AG_No2, DE_No, DL_MvtStock",
                new Dictionary<string, object?> { ["@p"] = piece!.Trim() }, ct);
            var enCours = lignes.Where(l => SageFormat.ToLong(l["DO_Type"]) is 24 or 25).ToList();
            if (enCours.Count == 0)
                return lignes.Count > 0
                    ? $"La pièce {piece.Trim()} est un bon de fabrication : la fabrication est déjà réalisée. Son contenu est donné par sage_ordre_fabrication_detail."
                    : $"Aucun ordre ni préparation de fabrication en cours n° {piece.Trim()}. Les ordres en cours sont listés par sage_ordres_fabrication_en_cours.";

            foreach (var doc in enCours.GroupBy(l => SageFormat.Text(l["AR_RefCompose"]).ToUpperInvariant()))
            {
                var composants = doc.Where(l => SageFormat.Text(l["AR_Ref"]).ToUpperInvariant() != doc.Key).ToList();
                var produits = doc.Except(composants).GroupBy(l => Cle(l, "AR_Ref"))
                    .Select(g => (g.Key, g.Sum(l => SageFormat.ToDecimal(l["Qte"])))).ToList();
                composes.AddRange(produits);

                var dateOrdre = doc.Max(l => (DateTime)l["DO_Date"]!);
                var sortis = lignes.Where(l => SageFormat.ToLong(l["DO_Type"]) == 26 && SageFormat.Text(l["AR_RefCompose"]).ToUpperInvariant() == doc.Key)
                    .GroupBy(l => (DateTime)l["DO_Date"]!)
                    .Where(b => Math.Abs((b.Key - dateOrdre).TotalDays) <= JoursLienBon
                                && !b.Any(l => Cle(l, "AR_Ref").Ref == doc.Key && SageFormat.ToLong(l["DL_MvtStock"]) == 1))
                    .SelectMany(b => b).Where(l => Cle(l, "AR_Ref").Ref != doc.Key && SageFormat.ToLong(l["DL_MvtStock"]) == 3)
                    .GroupBy(l => Cle(l, "AR_Ref")).Select(g => (doc.Key, g.Key, g.Sum(l => SageFormat.ToDecimal(l["Qte"])))).ToList();
                dejaSortis.AddRange(sortis);

                if (composants.Count == 0)
                {
                    if (sortis.Count > 0) composesServis.AddRange(produits.Select(p => p.Key));
                    else composesSansLigne.AddRange(produits);
                }
                foreach (var l in composants)
                {
                    var cle = Cle(l, "AR_Ref");
                    var qte = SageFormat.ToDecimal(l["Qte"]);
                    besoinsOf.Add((cle, qte));
                    if (depots is null || depots.Contains((int)SageFormat.ToLong(l["DE_No"])))
                        reservations[cle] = reservations.GetValueOrDefault(cle) + qte;
                }
            }
        }
        else
        {
            var produit = (new CleArticle(article!.Trim().ToUpperInvariant(), 0, 0), quantite is > 0 ? quantite.Value : 1m);
            composes.Add(produit);
            composesSansLigne.Add(produit);
        }

        var nomenclatures = await EclaterAsync(registry, base_sage,
            besoinsOf.Select(b => b.Cle.Ref).Concat(composesSansLigne.Select(c => c.Cle.Ref)), NiveauxMax, ct);
        foreach (var (cle, _) in composesSansLigne)
            if (Liens(nomenclatures, cle).Count == 0)
                return (parPiece ? $"L'ordre {piece!.Trim()} ne contient aucune ligne de composant pour {cle.Ref}. " : "") +
                       await SansNomenclatureAsync(registry, base_sage, cle.Ref, ct);

        // Pour f fois la fabrication demandée (1 = demande exacte) : besoins de premier niveau.
        IEnumerable<(CleArticle, decimal)> Besoins(decimal f) => besoinsOf.Select(b => (b.Cle, b.Qte * f))
            .Concat(composesSansLigne.SelectMany(c => Liens(nomenclatures, c.Cle).Select(l => (l.Cle, l.Fixe ? l.Qte : l.Qte * c.Qte * f))));

        var cles = nomenclatures.Values.SelectMany(n => n.Liens).Select(l => l.Cle)
            .Concat(besoinsOf.Select(b => b.Cle)).Concat(composes.Select(c => c.Cle)).Concat(dejaSortis.Select(d => d.Cle)).Distinct().ToList();
        var infos = await InfosArticlesAsync(registry, base_sage, cles.Select(c => c.Ref), ct);
        var gammes = await GammesAsync(registry, base_sage, cles, ct);
        var stock = await StockParCleAsync(registry, base_sage, cles, depots, ct);
        StockArticle S(CleArticle c) => stock.GetValueOrDefault(c) ?? StockArticle.Vide;
        decimal Dispo(CleArticle c) => S(c).Disponible + reservations.GetValueOrDefault(c);
        bool Suivi(CleArticle c) => infos.GetValueOrDefault(c.Ref)?.SuiviStock ?? true;
        var racines = composesSansLigne.Select(c => c.Cle.Ref).Concat(parPiece ? composes.Select(c => c.Cle.Ref) : []);
        Dictionary<CleArticle, Imputation> Calcul(decimal f, Func<CleArticle, decimal> reserve) =>
            Simuler(Besoins(f), nomenclatures, reserve, Suivi, racines);

        var immediat = Calcul(1, Dispo);
        var aTerme = Calcul(1, c => Dispo(c) + S(c).Com);
        var physique = Calcul(1, c => S(c).Sto);
        static bool Faisable(Dictionary<CleArticle, Imputation> r) => r.Values.All(i => i.Manquant <= 0);

        var sb = new StringBuilder();
        string Nom(CleArticle c) => Txt(c.Ref) + (gammes.TryGetValue(c, out var g) ? $" ({Txt(g)})" : "");
        string Design(CleArticle c) => Txt(infos.GetValueOrDefault(c.Ref)?.Designation ?? "");
        sb.Append(parPiece
            ? $"## Faisabilité de l'ordre de fabrication n° {Txt(piece!.Trim())}\n\n"
            : $"## Faisabilité : {Qte(composes[0].Qte)} × {Nom(composes[0].Cle)}\n\n");
        foreach (var (cle, qte) in composes)
            sb.Append($"- **{Nom(cle)}** {Design(cle)} — à fabriquer : {Qte(qte)} · déjà en stock : {Qte(S(cle).Sto)} " +
                      $"(disponible {Qte(S(cle).Disponible)})\n");

        var tableSortis = dejaSortis.Count == 0 ? "" :
            $"\n### Composants déjà sortis du stock pour cet ordre ({dejaSortis.Count:N0})\n\n" +
            Tableau(dejaSortis.Take(200).ToList(), ("Composant", d => Nom(d.Cle)), ("Désignation", d => Design(d.Cle)), ("Qté sortie", d => Qte(d.Qte))) +
            "\n*Lus sur le bon de fabrication de même numéro.*\n";
        if (immediat.Count == 0)
        {
            sb.Append("\n**✅ Ordre entièrement servi : tous ses composants sont déjà sortis du stock.** Il ne reste qu'à " +
                      "déclarer la fabrication terminée dans Sage.\n");
            return sb.Append(tableSortis).ToString();
        }
        if (dejaSortis.Count > 0)
            sb.Append($"\nOrdre **servi en partie** : {dejaSortis.Count:N0} composant(s) déjà sortis du stock ; l'analyse porte sur ceux qui restent à sortir.\n");
        if (composesServis.Count > 0)
            sb.Append($"\nDéjà entièrement servi(s) : {string.Join(", ", composesServis.Select(c => $"`{Nom(c)}`"))}.\n");

        sb.Append('\n');
        if (Faisable(immediat))
            sb.Append($"**✅ Fabrication possible : le stock disponible couvre tous les composants{(dejaSortis.Count > 0 ? " restants" : "")}.**\n");
        else if (Faisable(aTerme))
            sb.Append("**🟠 Pas immédiatement : possible après réception des quantités déjà commandées ou en fabrication.**\n");
        else
            sb.Append($"**❌ Stock insuffisant : {aTerme.Values.Count(i => i.Manquant > 0):N0} composant(s) manquent, même en " +
                      "comptant les commandes en cours.**\n");
        if (!Faisable(immediat) && Faisable(physique))
            sb.Append("\nLe stock physique suffirait, mais il est réservé par d'autres ordres de fabrication ou commandes clients.\n");

        // Quantité maximale : recherche dichotomique, la faisabilité étant décroissante avec la quantité.
        if (composes.Count == 1 && composes[0].Qte > 0)
        {
            var qte = composes[0].Qte;
            long Max(Func<CleArticle, decimal> reserve)
            {
                bool Ok(long n) => Faisable(Calcul(n / qte, reserve));
                if (!Ok(1)) return 0;
                long bas = 1, haut = 2;
                while (haut < CapaciteMax && Ok(haut)) { bas = haut; haut *= 2; }
                if (haut >= CapaciteMax) return CapaciteMax;
                while (haut - bas > 1) { var m = (bas + haut) / 2; if (Ok(m)) bas = m; else haut = m; }
                return bas;
            }
            static string Lib(long n) => n >= CapaciteMax ? "non limitée par le stock" : Qte(n);
            var max = Max(Dispo);
            sb.Append($"\n| Quantité maximale fabricable | |\n|---|---|\n| Avec le stock disponible | **{Lib(max)}** |\n" +
                      $"| Avec les quantités attendues en plus | {Lib(Max(c => Dispo(c) + S(c).Com))} |\n" +
                      $"| Stock physique, sans tenir compte des réservations | {Lib(Max(c => S(c).Sto))} |\n");
            if (max < CapaciteMax)
            {
                var limitants = Calcul((max + 1) / qte, Dispo).Where(kv => kv.Value.Manquant > 0).Select(kv => kv.Key).ToList();
                sb.Append($"\nComposant(s) limitant(s) : {string.Join(", ", limitants.Take(5).Select(c => $"`{Nom(c)}`"))}" +
                          (limitants.Count > 5 ? $" et {limitants.Count - 5:N0} autre(s)" : "") + ".\n");
            }
        }

        sb.Append("\n### Composants\n\n");
        var lignesTableau = immediat.OrderBy(kv => kv.Value.Niveau).ThenByDescending(kv => kv.Value.Manquant > 0).ToList();
        sb.Append(Tableau(lignesTableau.Take(300).ToList(),
            ("Niv.", kv => kv.Value.Niveau.ToString(CultureInfo.InvariantCulture)),
            ("Composant", kv => Nom(kv.Key)),
            ("Désignation", kv => Design(kv.Key)),
            ("Besoin", kv => Qte(kv.Value.Besoin)),
            ("Stock", kv => Suivi(kv.Key) ? Qte(S(kv.Key).Sto) : "non suivi"),
            ("Disponible", kv => Suivi(kv.Key) ? Qte(Dispo(kv.Key)) : "—"),
            ("Attendu", kv => S(kv.Key).Com != 0 ? Qte(S(kv.Key).Com) : ""),
            ("Manquant", kv => kv.Value.Manquant > 0 ? $"**{Qte(kv.Value.Manquant)}**" : ""),
            ("État", kv => kv.Value.Manquant > 0 ? "❌ manquant"
                : kv.Value.AFabriquer > 0 ? $"🔧 {Qte(kv.Value.AFabriquer)} à fabriquer d'abord" : "✅")));
        if (lignesTableau.Count > 300) sb.Append($"\n*300 composants affichés sur {lignesTableau.Count:N0}.*\n");
        sb.Append($"\n**{immediat.Count:N0} composants · {immediat.Values.Count(i => i.Manquant > 0):N0} manquant(s) · " +
                  $"{immediat.Values.Count(i => i.AFabriquer > 0):N0} sous-ensemble(s) à fabriquer d'abord**\n");

        var aCommander = aTerme.Where(kv => kv.Value.Manquant > 0).ToList();
        if (aCommander.Count > 0)
        {
            var fournisseurs = await FournisseursAsync(registry, base_sage, aCommander.Select(kv => kv.Key.Ref), ct);
            FournisseurArticle? F(CleArticle c) => fournisseurs.GetValueOrDefault(c.Ref)?.FirstOrDefault();
            sb.Append("\n### À approvisionner (au-delà des commandes en cours)\n\n");
            sb.Append(Tableau(aCommander.Take(300).ToList(),
                ("Composant", kv => Nom(kv.Key)),
                ("Désignation", kv => Design(kv.Key)),
                ("Quantité", kv => $"**{Qte(kv.Value.Manquant)}**"),
                ("Fournisseur", kv => F(kv.Key) is { } f ? Txt(f.Nom) : "—"),
                ("Réf. fournisseur", kv => Txt(F(kv.Key)?.Reference)),
                ("Délai", kv => F(kv.Key) is { Delai: > 0 } f ? $"{f.Delai} j" : "—"),
                ("Mini de commande", kv => F(kv.Key) is { QteMini: > 0 } f ? Qte(f.QteMini) : "—"),
                ("Prix d'achat", kv => F(kv.Key) is { Prix: > 0 } f ? SageFormat.Euro(f.Prix) : "—")));
        }

        sb.Append(tableSortis);
        sb.Append('\n').Append(NoteSources(nomenclatures, composesSansLigne.Select(c => c.Cle.Ref)
            .Concat(immediat.Where(kv => kv.Value.AFabriquer > 0).Select(kv => kv.Key.Ref))));
        sb.Append($"\n*Stock : {nomDepot}. Disponible = stock − réservé (autres ordres de fabrication et commandes clients)" +
                  (parPiece ? ", la réservation de cet ordre lui étant rendue" : "") +
                  ". Attendu = commandes fournisseurs et fabrications en cours, brut : une partie peut être destinée à d'autres besoins. " +
                  (parPiece ? "" : "Si un OF est déjà saisi pour ce besoin, interrogez plutôt par `piece`, sinon il compte deux fois. ") +
                  "Un article non suivi en stock n'est jamais bloquant.*\n");
        return sb.ToString();
    }

    [McpServerTool(Name = "sage_nomenclature")]
    [Description("Nomenclature d'un article fabriqué, éclatée sur plusieurs niveaux (composants des composants) : " +
                 "quantité par unité et pour la quantité demandée, gamme (taille, couleur), stock et disponible. " +
                 "Lue dans la fiche nomenclature Sage (F_NOMENCLAT) ou, à défaut, reconstituée depuis les derniers " +
                 "ordres et bons de fabrication (signalé). Pour savoir si le stock permet de fabriquer : " +
                 "sage_faisabilite_fabrication. Pour la consommation réelle et les coûts : sage_nomenclature_constatee.")]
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
        var racine = new CleArticle(article.Trim().ToUpperInvariant(), 0, 0);
        var qteDemandee = quantite is > 0 ? quantite.Value : 1m;
        var maxNiveaux = Math.Clamp(niveaux ?? 5, 1, NiveauxMax);

        var nomenclatures = await EclaterAsync(registry, base_sage, [racine.Ref], maxNiveaux, ct);
        if (Liens(nomenclatures, racine).Count == 0)
            return await SansNomenclatureAsync(registry, base_sage, racine.Ref, ct);

        // Aplatissement en arbre (parcours en profondeur), quantités cumulées depuis le haut.
        const int lignesMax = 500;
        var arbre = new List<(int Niveau, LienNomenclature Lien, decimal Qte, bool Eclate)>();
        void Parcourir(CleArticle compose, decimal qteParent, int niveau, HashSet<string> chemin)
        {
            foreach (var lien in Liens(nomenclatures, compose))
            {
                if (arbre.Count > lignesMax) return;
                var qte = lien.Fixe ? lien.Qte : lien.Qte * qteParent;
                var eclate = niveau < maxNiveaux && !chemin.Contains(lien.Cle.Ref) && Liens(nomenclatures, lien.Cle).Count > 0;
                arbre.Add((niveau, lien, qte, eclate));
                if (!eclate) continue;
                chemin.Add(lien.Cle.Ref);
                Parcourir(lien.Cle, qte, niveau + 1, chemin);
                chemin.Remove(lien.Cle.Ref);
            }
        }
        Parcourir(racine, qteDemandee, 1, [racine.Ref]);
        var tronque = arbre.Count > lignesMax;
        if (tronque) arbre.RemoveRange(lignesMax, arbre.Count - lignesMax);

        var cles = arbre.Select(a => a.Lien.Cle).Append(racine).Distinct().ToList();
        var infos = await InfosArticlesAsync(registry, base_sage, cles.Select(c => c.Ref), ct);
        var gammes = await GammesAsync(registry, base_sage, cles, ct);
        var stock = await StockParCleAsync(registry, base_sage, cles, null, ct);
        StockArticle S(CleArticle c) => stock.GetValueOrDefault(c) ?? StockArticle.Vide;
        bool Suivi(CleArticle c) => infos.GetValueOrDefault(c.Ref)?.SuiviStock ?? true;

        var sb = new StringBuilder();
        sb.Append($"## Nomenclature de {Txt(racine.Ref)} — {Txt(infos.GetValueOrDefault(racine.Ref)?.Designation)}\n\n");
        sb.Append($"Quantité calculée : **{Qte(qteDemandee)}** · stock du composé {Qte(S(racine).Sto)}, " +
                  $"disponible {Qte(S(racine).Disponible)}" +
                  (S(racine).Com != 0 ? $", en commande / fabrication {Qte(S(racine).Com)}" : "") + "\n\n");
        var colonnes = new List<(string, Func<(int Niveau, LienNomenclature Lien, decimal Qte, bool Eclate), string>)>
        {
            ("Niv.", a => a.Niveau.ToString(CultureInfo.InvariantCulture)),
            ("Composant", a => $"{new string('·', (a.Niveau - 1) * 2)}{(a.Niveau > 1 ? " " : "")}{Txt(a.Lien.Cle.Ref)}{(a.Eclate ? " ▸" : "")}"),
            ("Désignation", a => Txt(infos.GetValueOrDefault(a.Lien.Cle.Ref)?.Designation is { Length: > 0 } d ? d : a.Lien.Commentaire)),
            ("Qté / unité", a => Qte(a.Lien.Qte) + (a.Lien.Fixe ? " (fixe)" : "")),
            ($"Qté pour {Qte(qteDemandee)}", a => Qte(a.Qte)),
            ("Stock", a => Suivi(a.Lien.Cle) ? Qte(S(a.Lien.Cle).Sto) : "non suivi"),
            ("Disponible", a => Suivi(a.Lien.Cle) ? Qte(S(a.Lien.Cle).Disponible) : "—"),
            ("Attendu", a => S(a.Lien.Cle).Com != 0 ? Qte(S(a.Lien.Cle).Com) : "")
        };
        if (gammes.Count > 0) colonnes.Insert(3, ("Gamme", a => Txt(gammes.GetValueOrDefault(a.Lien.Cle, ""))));
        sb.Append(Tableau(arbre, [.. colonnes]));
        sb.Append($"\n**{arbre.Count:N0} lignes sur {arbre.Max(a => a.Niveau)} niveau(x)**\n");
        if (tronque) sb.Append($"\n*Nomenclature tronquée à {lignesMax} lignes : réduisez `niveaux`.*\n");

        sb.Append('\n').Append(NoteSources(nomenclatures, arbre.Where(a => a.Eclate).Select(a => a.Lien.Cle.Ref).Prepend(racine.Ref)));
        sb.Append("\n*▸ = sous-ensemble éclaté au niveau suivant. Disponible = stock − réservé, tous dépôts" +
                  (gammes.Count > 0 ? ", par taille / couleur" : "") + ". Quantité fixe : indépendante de la quantité " +
                  "fabriquée. Faisabilité avec le stock : sage_faisabilite_fabrication.*\n");
        return sb.ToString();
    }

    [McpServerTool(Name = "sage_fiche_article_fabrication")]
    [Description("Fiche d'un article vu de la fabrication, qu'il soit composant ou fabriqué : identité, stock par dépôt, " +
                 "fournisseurs (référence, prix, délai), ordres de fabrication en cours qui le consomment ou le " +
                 "fabriquent, et nomenclatures qui l'utilisent.")]
    public static async Task<string> FicheArticleFabrication(
        SageDatabaseRegistry registry,
        [Description("Référence exacte de l'article (une référence partielle renvoie des suggestions).")] string? article = null,
        [Description("Nom de la base Sage (vide = base par défaut).")] string? base_sage = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(article)) return "Indiquez la référence de l'article (paramètre `article`).";
        var reference = article.Trim().ToUpperInvariant();
        var prms = new Dictionary<string, object?> { ["@r"] = reference };

        var info = (await InfosArticlesAsync(registry, base_sage, [reference], ct)).GetValueOrDefault(reference);
        if (info is null)
        {
            var proches = await registry.QueryAsync(base_sage,
                "SELECT TOP (10) AR_Ref, AR_Design FROM F_ARTICLE WHERE AR_Ref LIKE @x OR AR_Design LIKE @x ORDER BY AR_Ref OPTION (MAXDOP 1)",
                new Dictionary<string, object?> { ["@x"] = $"%{article.Trim()}%" }, ct);
            return $"Aucun article de référence « {article.Trim()} »." + (proches.Count == 0 ? "" :
                " Articles approchants : " + string.Join(", ", proches.Select(p => $"`{Txt(p["AR_Ref"])}` ({Txt(p["AR_Design"])})")) + ".");
        }

        var sb = new StringBuilder($"## {Txt(reference)} — {Txt(info.Designation)}\n\n");
        sb.Append($"- **Famille :** {Txt(info.Famille)}{(info.Unite.Length > 0 ? $" · **Unité :** {Txt(info.Unite)}" : "")}\n");
        sb.Append($"- **Nomenclature déclarée :** {(info.TypeNomenclature == 0 ? "aucune" : "oui")}" +
                  $" · **Suivi en stock :** {(info.SuiviStock ? "oui" : "non")}{(info.EnSommeil ? " · **article en sommeil**" : "")}\n");

        var depots = await registry.QueryAsync(base_sage,
            @"SELECT s.DE_No, d.DE_Intitule, s.AS_QteSto, s.AS_QteRes, s.AS_QteCom, s.AS_QteMini
              FROM F_ARTSTOCK s LEFT JOIN F_DEPOT d ON d.DE_No = s.DE_No WHERE s.AR_Ref = @r ORDER BY s.DE_No", prms, ct);
        sb.Append("\n### Stock par dépôt\n\n");
        if (depots.Count == 0) sb.Append("*Aucun stock enregistré.*\n");
        else
        {
            sb.Append(Tableau(depots,
                ("Dépôt", d => Txt(d["DE_Intitule"])),
                ("Stock", d => Qte(SageFormat.ToDecimal(d["AS_QteSto"]))),
                ("Réservé", d => Qte(SageFormat.ToDecimal(d["AS_QteRes"]))),
                ("Disponible", d => Qte(SageFormat.ToDecimal(d["AS_QteSto"]) - SageFormat.ToDecimal(d["AS_QteRes"]))),
                ("Attendu", d => Qte(SageFormat.ToDecimal(d["AS_QteCom"]))),
                ("Stock mini", d => Qte(SageFormat.ToDecimal(d["AS_QteMini"])))));
            var sto = depots.Sum(d => SageFormat.ToDecimal(d["AS_QteSto"]));
            var res = depots.Sum(d => SageFormat.ToDecimal(d["AS_QteRes"]));
            sb.Append($"\n**Total : stock {Qte(sto)} · disponible {Qte(sto - res)}**\n");
        }

        var fournisseurs = (await FournisseursAsync(registry, base_sage, [reference], ct)).GetValueOrDefault(reference) ?? [];
        sb.Append("\n### Fournisseurs\n\n");
        sb.Append(fournisseurs.Count == 0 ? "*Aucun fournisseur rattaché à l'article.*\n" : Tableau(fournisseurs,
            ("Fournisseur", f => Txt(f.Nom) + (f.Principal ? " (principal)" : "")),
            ("Réf. fournisseur", f => Txt(f.Reference)),
            ("Prix d'achat", f => f.Prix > 0 ? SageFormat.Euro(f.Prix) : "—"),
            ("Délai", f => f.Delai > 0 ? $"{f.Delai} j" : "—"),
            ("Mini de commande", f => f.QteMini > 0 ? Qte(f.QteMini) : "—")));

        // Recherche par AR_Ref (indexé) : lignes d'OF où l'article est composant, ou est le composé lui-même.
        var ofs = await registry.QueryAsync(base_sage,
            @"SELECT DO_Type, DO_Piece, AR_RefCompose, SUM(DL_Qte) AS Qte
              FROM F_DOCLIGNE WHERE AR_Ref = @r AND DO_Domaine = 2 AND DO_Type IN (24, 25) AND AR_RefCompose <> ''
              GROUP BY DO_Type, DO_Piece, AR_RefCompose", prms, ct);
        if (ofs.Count > 0)
        {
            var entetes = await EntetesOrdresAsync(registry, base_sage, ct);
            var lignes = ofs.Select(o => new
            {
                Type = (int)SageFormat.ToLong(o["DO_Type"]),
                Piece = SageFormat.Text(o["DO_Piece"]),
                Compose = SageFormat.Text(o["AR_RefCompose"]),
                Qte = SageFormat.ToDecimal(o["Qte"]),
                Prevue = entetes.GetValueOrDefault(((int)SageFormat.ToLong(o["DO_Type"]), SageFormat.Text(o["DO_Piece"]))).Prevue
            }).OrderBy(o => o.Prevue ?? DateTime.MaxValue).ToList();
            foreach (var g in lignes.GroupBy(o => string.Equals(o.Compose, reference, StringComparison.OrdinalIgnoreCase)))
            {
                var tous = g.ToList();
                sb.Append($"\n### Ordres en cours qui {(g.Key ? "fabriquent" : "consomment")} cet article\n\n");
                sb.Append(Tableau(tous.Take(30).ToList(),
                    ("Pièce", o => Txt(o.Piece)), ("Type", o => TypeDocument(o.Type)), ("Composé", o => Txt(o.Compose)),
                    ("Prévu le", o => o.Prevue is DateTime p ? SageFormat.Date(p) : "non planifié"), ("Qté", o => Qte(o.Qte))));
                sb.Append($"\n**{tous.Count:N0} ordre(s) · {Qte(tous.Sum(o => o.Qte))} au total**" +
                          (tous.Count > 30 ? " (30 premiers affichés)" : "") + "\n");
            }
        }
        else sb.Append("\n*Aucun ordre de fabrication en cours ne concerne cet article.*\n");

        var emplois = await registry.QueryAsync(base_sage,
            @"SELECT TOP (30) AR_Ref, SUM(NO_Qte) AS Qte, COUNT(*) OVER () AS Nb FROM F_NOMENCLAT WHERE NO_RefDet = @r
              GROUP BY AR_Ref ORDER BY AR_Ref", prms, ct);
        if (emplois.Count > 0)
        {
            sb.Append($"\n### Nomenclatures déclarées qui l'utilisent ({SageFormat.ToLong(emplois[0]["Nb"]):N0})\n\n");
            var infosEmplois = await InfosArticlesAsync(registry, base_sage, emplois.Select(e => SageFormat.Text(e["AR_Ref"])), ct);
            sb.Append(Tableau(emplois, ("Composé", e => Txt(e["AR_Ref"])),
                ("Désignation", e => Txt(infosEmplois.GetValueOrDefault(SageFormat.Text(e["AR_Ref"]))?.Designation)),
                ("Qté", e => Qte(SageFormat.ToDecimal(e["Qte"])))));
        }
        sb.Append("\n*Composants de l'article s'il est fabriqué : sage_nomenclature. Emplois constatés dans les bons : sage_cas_emploi_composant.*\n");
        return sb.ToString();
    }

    // ---------------------------------------------------------------------------------------------------------

    /// <summary>Article, éventuellement décliné par énumérés de gamme (0 = sans gamme). Référence en majuscules.</summary>
    private readonly record struct CleArticle(string Ref, int Gamme1, int Gamme2);

    /// <summary>Quantité d'un composant pour une unité de composé. GammeC1/C2 : énumérés du composé concernés (0 = tous).</summary>
    private sealed record LienNomenclature(CleArticle Cle, int GammeC1, int GammeC2, decimal Qte, bool Fixe, string Commentaire);

    /// <summary>
    /// Documents = 0 : nomenclature déclarée ; sinon nombre de documents de fabrication dont elle est déduite.
    /// Plafond : aucun de ces documents ne déclare la quantité fabriquée, les quantités par unité sont des maximums.
    /// </summary>
    private sealed record NomenclatureArticle(List<LienNomenclature> Liens, int Documents, List<string> Occasionnels, bool Plafond = false);

    private sealed class Imputation(int niveau)
    {
        public int Niveau { get; set; } = niveau;
        public decimal Besoin { get; set; }
        public decimal AFabriquer { get; set; }
        public decimal Manquant { get; set; }
    }

    private sealed record InfoArticle(string Designation, string Famille, string Unite, bool SuiviStock, int TypeNomenclature, bool EnSommeil);

    private sealed record FournisseurArticle(string Nom, string Reference, decimal Prix, long Delai, decimal QteMini, bool Principal);

    private static CleArticle Cle(IReadOnlyDictionary<string, object?> r, string colonne)
        => new(SageFormat.Text(r[colonne]).ToUpperInvariant(), (int)SageFormat.ToLong(r["AG_No1"]), (int)SageFormat.ToLong(r["AG_No2"]));

    /// <summary>
    /// Composants d'un composé. Les lignes propres à un énuméré du composé ne s'appliquent qu'à lui ; si l'énuméré
    /// demandé n'est pas connu, la déclinaison la plus gourmande est retenue pour chaque composant.
    /// </summary>
    private static List<LienNomenclature> Liens(Dictionary<string, NomenclatureArticle> nomenclatures, CleArticle compose)
    {
        if (!nomenclatures.TryGetValue(compose.Ref, out var n)) return [];
        if (n.Liens.All(l => l is { GammeC1: 0, GammeC2: 0 })) return n.Liens;
        return n.Liens
            .Where(l => (l.GammeC1 == 0 || compose.Gamme1 == 0 || l.GammeC1 == compose.Gamme1)
                        && (l.GammeC2 == 0 || compose.Gamme2 == 0 || l.GammeC2 == compose.Gamme2))
            .GroupBy(l => (l.Cle, l.Fixe))
            .Select(g =>
            {
                var commun = g.Where(l => l is { GammeC1: 0, GammeC2: 0 }).Sum(l => l.Qte);
                var propre = g.Where(l => l is not { GammeC1: 0, GammeC2: 0 }).Select(l => l.Qte).DefaultIfEmpty(0).Max();
                return g.First() with { GammeC1 = 0, GammeC2 = 0, Qte = commun + propre };
            }).ToList();
    }

    /// <summary>
    /// Impute les besoins sur une réserve de stock partagée. Ce que le stock ne couvre pas est éclaté si l'article a une
    /// nomenclature, sinon compté manquant. <paramref name="racines"/> : composés demandés, jamais éclatés à nouveau.
    /// </summary>
    private static Dictionary<CleArticle, Imputation> Simuler(
        IEnumerable<(CleArticle Cle, decimal Qte)> besoins, Dictionary<string, NomenclatureArticle> nomenclatures,
        Func<CleArticle, decimal> reserve, Func<CleArticle, bool> suivi, IEnumerable<string> racines)
    {
        var restant = new Dictionary<CleArticle, decimal>();
        var resultat = new Dictionary<CleArticle, Imputation>();
        var chemin = new HashSet<string>(racines);

        void Imputer(CleArticle cle, decimal qte, int niveau)
        {
            if (qte <= 0) return;
            if (!resultat.TryGetValue(cle, out var i)) resultat[cle] = i = new Imputation(niveau);
            i.Niveau = Math.Min(i.Niveau, niveau);
            i.Besoin += qte;
            if (!suivi(cle)) return;

            if (!restant.TryGetValue(cle, out var dispo)) dispo = Math.Max(0, reserve(cle));
            var pris = Math.Min(dispo, qte);
            restant[cle] = dispo - pris;
            // Arrondi : les quantités constatées sont des quotients, un reliquat infime n'est pas un manque.
            var reste = Math.Round(qte - pris, 4);
            if (reste <= 0) return;

            var liens = niveau < NiveauxMax && !chemin.Contains(cle.Ref) ? Liens(nomenclatures, cle) : [];
            if (liens.Count == 0) { i.Manquant += reste; return; }
            i.AFabriquer += reste;
            chemin.Add(cle.Ref);
            foreach (var l in liens) Imputer(l.Cle, l.Fixe ? l.Qte : l.Qte * reste, niveau + 1);
            chemin.Remove(cle.Ref);
        }

        foreach (var (cle, qte) in besoins) Imputer(cle, qte, 1);
        return resultat;
    }

    /// <summary>Charge les nomenclatures niveau par niveau ; chaque article n'est lu qu'une fois (garde contre les cycles).</summary>
    private static async Task<Dictionary<string, NomenclatureArticle>> EclaterAsync(
        SageDatabaseRegistry registry, string? baseSage, IEnumerable<string> refs, int niveaux, CancellationToken ct)
    {
        var result = new Dictionary<string, NomenclatureArticle>();
        var vus = new HashSet<string>();
        var aLire = refs.Where(vus.Add).ToList();
        for (var niveau = 1; niveau <= niveaux && aLire.Count > 0; niveau++)
        {
            var lus = await NomenclaturesDeclareesAsync(registry, baseSage, aLire, ct);
            foreach (var (k, v) in await NomenclaturesConstateesAsync(registry, baseSage, aLire.Where(r => !lus.ContainsKey(r)), ct))
                lus[k] = v;
            foreach (var (k, v) in lus) result[k] = v;
            aLire = lus.Values.SelectMany(n => n.Liens).Select(l => l.Cle.Ref).Where(vus.Add).ToList();
        }
        return result;
    }

    private static async Task<Dictionary<string, NomenclatureArticle>> NomenclaturesDeclareesAsync(
        SageDatabaseRegistry registry, string? baseSage, IEnumerable<string> refs, CancellationToken ct)
    {
        var rows = await ParPaquetsAsync(registry, baseSage, refs, liste =>
            $@"SELECT AR_Ref, NO_RefDet, AG_No1, AG_No2, AG_No1Comp, AG_No2Comp, NO_Type, SUM(NO_Qte) AS Qte,
                      MIN(NO_Ordre) AS Ordre, MAX(NO_Commentaire) AS Commentaire
               FROM F_NOMENCLAT WHERE AR_Ref IN ({liste})
               GROUP BY AR_Ref, NO_RefDet, AG_No1, AG_No2, AG_No1Comp, AG_No2Comp, NO_Type", null, ct);
        return rows.Where(r => SageFormat.Text(r["NO_RefDet"]).Length > 0)
            .GroupBy(r => SageFormat.Text(r["AR_Ref"]).ToUpperInvariant())
            .ToDictionary(g => g.Key, g => new NomenclatureArticle(
                g.OrderBy(r => SageFormat.ToLong(r["Ordre"])).Select(r => new LienNomenclature(
                    Cle(r, "NO_RefDet"), (int)SageFormat.ToLong(r["AG_No1Comp"]), (int)SageFormat.ToLong(r["AG_No2Comp"]),
                    SageFormat.ToDecimal(r["Qte"]), SageFormat.ToLong(r["NO_Type"]) == 1, SageFormat.Text(r["Commentaire"]))).ToList(),
                0, []));
    }

    /// <summary>
    /// Nomenclatures déduites des <see cref="DocumentsConstates"/> derniers documents de fabrication dont la quantité de
    /// composé est connue : quantité médiane par unité des composants présents dans au moins la moitié d'entre eux. Les
    /// autres sont des variantes ou remplacements, signalés mais non comptés.
    /// <para>
    /// Si aucun document ne donne la quantité, on retient la plus
    /// petite consommation relevée sur un bon : un bon fabriquant au moins une unité, c'est un <b>plafond</b> par unité.
    /// Un verdict « possible » reste donc sûr, un verdict « insuffisant » peut être pessimiste.
    /// </para>
    /// </summary>
    private static async Task<Dictionary<string, NomenclatureArticle>> NomenclaturesConstateesAsync(
        SageDatabaseRegistry registry, string? baseSage, IEnumerable<string> refs, CancellationToken ct)
    {
        var rows = await ParPaquetsAsync(registry, baseSage, refs, liste =>
            $@"SELECT AR_RefCompose, DO_Type, DO_Piece, DO_Date, AR_Ref, AG_No1, AG_No2, DL_MvtStock, SUM(DL_Qte) AS Qte
               FROM F_DOCLIGNE
               WHERE DO_Domaine = 2 AND DO_Type IN (24, 25, 26) AND AR_RefCompose IN ({liste}) AND AR_Ref <> ''
               GROUP BY AR_RefCompose, DO_Type, DO_Piece, DO_Date, AR_Ref, AG_No1, AG_No2, DL_MvtStock
               OPTION (MAXDOP 1)", null, ct);

        var result = new Dictionary<string, NomenclatureArticle>();
        foreach (var compose in rows.GroupBy(r => SageFormat.Text(r["AR_RefCompose"]).ToUpperInvariant()))
        {
            // Sur un bon, composé = entrée (1) et composant = sortie (3) ; sur un ordre, aucun mouvement.
            var documents = compose
                .GroupBy(r => (Bon: SageFormat.ToLong(r["DO_Type"]) == 26, Piece: SageFormat.Text(r["DO_Piece"]), Date: (DateTime)r["DO_Date"]!))
                .Select(d => (d.Key.Bon, d.Key.Piece, d.Key.Date,
                    Produit: d.Where(r => Cle(r, "AR_Ref").Ref == compose.Key && (!d.Key.Bon || SageFormat.ToLong(r["DL_MvtStock"]) == 1))
                        .Sum(r => SageFormat.ToDecimal(r["Qte"])),
                    Lignes: d.Where(r => Cle(r, "AR_Ref").Ref != compose.Key && (!d.Key.Bon || SageFormat.ToLong(r["DL_MvtStock"]) == 3))
                        .Select(r => (Cle: Cle(r, "AR_Ref"), Qte: SageFormat.ToDecimal(r["Qte"]))).ToList()))
                .ToList();
            // Un ordre servi en partie se lit avec son bon de même numéro : quantité d'un côté, composants des deux.
            var ordres = documents.Where(d => !d.Bon).ToList();
            var bons = documents.Where(d => d.Bon).ToLookup(d => d.Piece);
            var rattaches = new HashSet<(string, DateTime)>();
            var fusionnes = ordres.Select(o =>
            {
                var lies = bons[o.Piece].Where(b => b.Produit <= 0 && Math.Abs((b.Date - o.Date).TotalDays) <= JoursLienBon).ToList();
                foreach (var b in lies) rattaches.Add((b.Piece, b.Date));
                return o with { Lignes = [.. o.Lignes, .. lies.SelectMany(b => b.Lignes)] };
            }).ToList();
            var docs = fusionnes.Concat(documents.Where(d => d.Bon && !rattaches.Contains((d.Piece, d.Date))))
                .Select(d => (d.Date, d.Produit, Composants: d.Lignes.GroupBy(l => l.Cle).ToDictionary(g => g.Key, g => g.Sum(l => l.Qte))))
                .Where(d => d.Composants.Count > 0).OrderByDescending(d => d.Date).ToList();
            var plafond = docs.All(d => d.Produit <= 0);
            docs = docs.Where(d => plafond || d.Produit > 0).Take(DocumentsConstates).ToList();
            if (docs.Count == 0) continue;

            var composantsVus = docs.SelectMany(d => d.Composants.Select(c => (c.Key, Ratio: plafond ? c.Value : c.Value / d.Produit)))
                .GroupBy(c => c.Key).ToList();
            var liens = composantsVus.Where(g => g.Count() * 2 >= docs.Count)
                .Select(g => new LienNomenclature(g.Key, 0, 0, Math.Round(plafond ? g.Min(c => c.Ratio) : Mediane(g.Select(c => c.Ratio)) ?? 0, 6), false, ""))
                .Where(l => l.Qte > 0).OrderBy(l => l.Cle.Ref, StringComparer.Ordinal).ToList();
            if (liens.Count > 0)
                result[compose.Key] = new NomenclatureArticle(liens, docs.Count,
                    composantsVus.Where(g => g.Count() * 2 < docs.Count).Select(g => g.Key.Ref).Distinct().ToList(), plafond);
        }
        return result;
    }

    private static string NoteSources(Dictionary<string, NomenclatureArticle> nomenclatures, IEnumerable<string> refs)
    {
        var constatees = refs.Distinct().Where(r => nomenclatures.GetValueOrDefault(r) is { Documents: > 0 }).ToList();
        if (constatees.Count == 0) return "";
        var sb = new StringBuilder("⚠️ Nomenclature non saisie dans Sage, reconstituée depuis les derniers documents de fabrication : ");
        sb.Append(string.Join(", ", constatees.Take(10).Select(r => $"`{Txt(r)}` ({nomenclatures[r].Documents} document(s))")));
        if (constatees.Count > 10) sb.Append($" et {constatees.Count - 10:N0} autre(s)");
        sb.Append(". À valider avant de lancer la fabrication.\n");
        var plafonds = constatees.Where(r => nomenclatures[r].Plafond).ToList();
        if (plafonds.Count > 0)
            sb.Append($"\n⚠️ **Quantités par unité non connues** pour {string.Join(", ", plafonds.Take(10).Select(r => $"`{Txt(r)}`"))} : aucun bon ne " +
                      "déclare la quantité fabriquée. Le calcul retient la plus petite consommation relevée sur un bon, " +
                      "c'est-à-dire un maximum par unité : un résultat « possible » est fiable, un manque est peut-être surestimé.\n");
        foreach (var r in constatees.Where(r => nomenclatures[r].Occasionnels.Count > 0).Take(5))
            sb.Append($"\nComposants occasionnels de `{Txt(r)}`, non comptés : " +
                      string.Join(", ", nomenclatures[r].Occasionnels.Take(15).Select(o => $"`{Txt(o)}`")) +
                      (nomenclatures[r].Occasionnels.Count > 15 ? "…" : "") + ".\n");
        return sb.ToString();
    }

    /// <summary>Exécute une requête à clause IN par paquets de 500 références (limite de paramètres SQL Server).</summary>
    private static async Task<List<IReadOnlyDictionary<string, object?>>> ParPaquetsAsync(
        SageDatabaseRegistry registry, string? baseSage, IEnumerable<string> refs, Func<string, string> sql,
        Dictionary<string, object?>? communs, CancellationToken ct)
    {
        var rows = new List<IReadOnlyDictionary<string, object?>>();
        foreach (var paquet in refs.Where(r => r.Length > 0).Distinct().Chunk(500))
        {
            var noms = paquet.Select((_, i) => $"@r{i}").ToList();
            var prms = new Dictionary<string, object?>(communs ?? []);
            for (var i = 0; i < paquet.Length; i++) prms[noms[i]] = paquet[i];
            rows.AddRange(await registry.QueryAsync(baseSage, sql(string.Join(", ", noms)), prms, ct));
        }
        return rows;
    }

    private static async Task<Dictionary<string, InfoArticle>> InfosArticlesAsync(
        SageDatabaseRegistry registry, string? baseSage, IEnumerable<string> refs, CancellationToken ct)
    {
        var rows = await ParPaquetsAsync(registry, baseSage, refs, liste =>
            $@"SELECT a.AR_Ref, a.AR_Design, a.FA_CodeFamille, a.AR_SuiviStock, a.AR_Nomencl, a.AR_Sommeil, u.U_Intitule
               FROM F_ARTICLE a LEFT JOIN P_UNITE u ON u.cbIndice = a.AR_UniteVen
               WHERE a.AR_Ref IN ({liste})", null, ct);
        var result = new Dictionary<string, InfoArticle>(StringComparer.OrdinalIgnoreCase);
        foreach (var r in rows)
            result[SageFormat.Text(r["AR_Ref"])] = new InfoArticle(SageFormat.Text(r["AR_Design"]), SageFormat.Text(r["FA_CodeFamille"]),
                SageFormat.Text(r["U_Intitule"]), SageFormat.ToLong(r["AR_SuiviStock"]) != 0,
                (int)SageFormat.ToLong(r["AR_Nomencl"]), SageFormat.ToLong(r["AR_Sommeil"]) != 0);
        return result;
    }

    /// <summary>Libellés des énumérés (« Marine / 38 ») des articles déclinés en gamme.</summary>
    private static async Task<Dictionary<CleArticle, string>> GammesAsync(
        SageDatabaseRegistry registry, string? baseSage, IEnumerable<CleArticle> cles, CancellationToken ct)
    {
        var declines = cles.Where(c => c.Gamme1 != 0 || c.Gamme2 != 0).ToList();
        var rows = await ParPaquetsAsync(registry, baseSage, declines.Select(c => c.Ref), liste =>
            $"SELECT AR_Ref, AG_No, EG_Enumere FROM F_ARTGAMME WHERE AR_Ref IN ({liste})", null, ct);
        var libelles = new Dictionary<(string, int), string>();
        foreach (var r in rows)
            libelles[(SageFormat.Text(r["AR_Ref"]).ToUpperInvariant(), (int)SageFormat.ToLong(r["AG_No"]))] = SageFormat.Text(r["EG_Enumere"]);
        return declines.Distinct().ToDictionary(c => c, c => string.Join(" / ",
            new[] { c.Gamme1, c.Gamme2 }.Where(g => g != 0).Select(g => libelles.GetValueOrDefault((c.Ref, g), $"#{g}"))));
    }

    /// <summary>Stock par article (F_ARTSTOCK) ou par énuméré de gamme (F_GAMSTOCK), limité aux dépôts indiqués.</summary>
    private static async Task<Dictionary<CleArticle, StockArticle>> StockParCleAsync(
        SageDatabaseRegistry registry, string? baseSage, IReadOnlyCollection<CleArticle> cles, List<int>? depots, CancellationToken ct)
    {
        // Numéros de dépôt lus en base (entiers) : interpolables sans risque.
        var filtre = depots is null ? "" : $" AND DE_No IN ({string.Join(", ", depots)})";
        var rows = await ParPaquetsAsync(registry, baseSage, cles.Where(c => c is { Gamme1: 0, Gamme2: 0 }).Select(c => c.Ref), liste =>
            $@"SELECT AR_Ref, 0 AS AG_No1, 0 AS AG_No2, SUM(AS_QteSto) AS Sto, SUM(AS_QteRes) AS Res, SUM(AS_QteCom) AS Com
               FROM F_ARTSTOCK WHERE AR_Ref IN ({liste}){filtre} GROUP BY AR_Ref", null, ct);
        rows.AddRange(await ParPaquetsAsync(registry, baseSage, cles.Where(c => c.Gamme1 != 0 || c.Gamme2 != 0).Select(c => c.Ref), liste =>
            $@"SELECT AR_Ref, AG_No1, AG_No2, SUM(GS_QteSto) AS Sto, SUM(GS_QteRes) AS Res, SUM(GS_QteCom) AS Com
               FROM F_GAMSTOCK WHERE AR_Ref IN ({liste}){filtre} GROUP BY AR_Ref, AG_No1, AG_No2", null, ct));
        var result = new Dictionary<CleArticle, StockArticle>();
        foreach (var r in rows)
            result[Cle(r, "AR_Ref")] = new StockArticle(
                SageFormat.ToDecimal(r["Sto"]), SageFormat.ToDecimal(r["Res"]), SageFormat.ToDecimal(r["Com"]));
        return result;
    }

    /// <summary>Fournisseurs par article (F_ARTFOURNISS), le principal en tête. Noms lus à part (voir pièges F_COMPTET).</summary>
    private static async Task<Dictionary<string, List<FournisseurArticle>>> FournisseursAsync(
        SageDatabaseRegistry registry, string? baseSage, IEnumerable<string> refs, CancellationToken ct)
    {
        var rows = await ParPaquetsAsync(registry, baseSage, refs, liste =>
            $@"SELECT AR_Ref, CT_Num, AF_RefFourniss, AF_PrixAch, AF_DelaiAppro, AF_QteMini, AF_Principal
               FROM F_ARTFOURNISS WHERE AR_Ref IN ({liste})", null, ct);
        var noms = (await ParPaquetsAsync(registry, baseSage, rows.Select(r => SageFormat.Text(r["CT_Num"])), liste =>
                $"SELECT CT_Num, CT_Intitule FROM F_COMPTET WHERE CT_Num IN ({liste})", null, ct))
            .GroupBy(r => SageFormat.Text(r["CT_Num"])).ToDictionary(g => g.Key, g => SageFormat.Text(g.First()["CT_Intitule"]));
        return rows.GroupBy(r => SageFormat.Text(r["AR_Ref"]).ToUpperInvariant()).ToDictionary(g => g.Key, g => g
            .Select(r => new FournisseurArticle(
                noms.GetValueOrDefault(SageFormat.Text(r["CT_Num"]), SageFormat.Text(r["CT_Num"])), SageFormat.Text(r["AF_RefFourniss"]),
                SageFormat.ToDecimal(r["AF_PrixAch"]), SageFormat.ToLong(r["AF_DelaiAppro"]), SageFormat.ToDecimal(r["AF_QteMini"]),
                SageFormat.ToLong(r["AF_Principal"]) == 1))
            .OrderByDescending(f => f.Principal).ToList());
    }
}
