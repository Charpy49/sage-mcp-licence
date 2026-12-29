namespace Sage100Mcp.Data;

public enum TypeChamp { Texte, Entier, Nombre, Montant, Date, Code, Pourcent }

/// <summary>
/// Champ interrogeable. <paramref name="Sql"/> est une expression écrite par nous (jamais par l'appelant) ; pour un
/// champ de <see cref="LienSage"/>, <c>{t}</c> y désigne l'alias de la table liée.
/// <paramref name="Complement"/> : information libre ou gamme, propre à la base (<see cref="SageInfosLibres"/>).
/// </summary>
public sealed record ChampSage(
    string Nom, TypeChamp Type, string Sql, string Description, IReadOnlyDictionary<int, string>? Codes = null,
    bool Complement = false);

/// <summary>
/// Table liée (libellés, attributs). Elle n'est jamais jointe telle quelle à la table principale : un filtre n'en
/// joint que les clés retenues, et les libellés sont joints après agrégation (pièges de performance de CLAUDE.md).
/// </summary>
/// <param name="Cle">Colonne clé, unique dans la table liée compte tenu de <paramref name="Condition"/>.</param>
/// <param name="CleLocale">Expression correspondante côté table principale.</param>
public sealed record LienSage(
    string Nom, string Table, string Cle, string CleLocale, IReadOnlyList<ChampSage> Champs, string? Condition = null);

/// <param name="OutilRequis">Outil dont la licence doit disposer pour que l'objet soit visible (offres).</param>
public sealed record ObjetSage(
    string Nom,
    string Description,
    string Source,
    string? Condition,
    IReadOnlyList<ChampSage> Champs,
    IReadOnlyList<LienSage> Liens,
    IReadOnlyList<string> ChampsDefaut,
    string TriDefaut,
    bool TriDefautDecroissant,
    IReadOnlyList<string> Pieges,
    string? OutilRequis = null);

/// <summary>
/// Liste fermée des objets et champs que <c>sage_requete</c> peut lire. Tout ce qui n'y figure pas est inaccessible :
/// c'est ici, et nulle part ailleurs, qu'on ouvre un champ.
/// </summary>
public static class SageCatalogue
{
    private static readonly Dictionary<int, string> OuiNon = new() { [0] = "non", [1] = "oui" };

    /// <summary>Sage laisse les dates non saisies à une date plancher (01/01/1753) : on les rend nulles.</summary>
    internal static string DateOpt(string colonne) => $"CASE WHEN {colonne} >= '19000102' THEN {colonne} END";

    private static LienSage Client(string cleLocale) => new("client", "F_COMPTET", "CT_Num", cleLocale,
    [
        new("client.nom", TypeChamp.Texte, "{t}.CT_Intitule", "Raison sociale du client."),
        new("client.code_postal", TypeChamp.Texte, "{t}.CT_CodePostal", "Code postal (filtrer un département avec commence_par)."),
        new("client.ville", TypeChamp.Texte, "{t}.CT_Ville", "Ville."),
        new("client.pays", TypeChamp.Texte, "{t}.CT_Pays", "Pays ; souvent vide pour la France."),
    ]);

    private static LienSage Commercial(string cleLocale) => new("commercial", "F_COLLABORATEUR", "CO_No", cleLocale,
    [
        new("commercial.nom", TypeChamp.Texte, "{t}.CO_Nom", "Nom du commercial."),
        new("commercial.prenom", TypeChamp.Texte, "{t}.CO_Prenom", "Prénom du commercial."),
    ]);

    private static LienSage Depot(string cleLocale) => new("depot", "F_DEPOT", "DE_No", cleLocale,
        [new("depot.nom", TypeChamp.Texte, "{t}.DE_Intitule", "Nom du dépôt.")]);

    private static LienSage Article(string cleLocale) => new("article", "F_ARTICLE", "AR_Ref", cleLocale,
    [
        new("article.designation", TypeChamp.Texte, "{t}.AR_Design", "Désignation de l'article."),
        new("article.famille", TypeChamp.Texte, "{t}.FA_CodeFamille", "Code de la famille de l'article."),
        new("article.prix_achat", TypeChamp.Montant, "{t}.AR_PrixAch", "Prix d'achat de la fiche article."),
        new("article.sommeil", TypeChamp.Code, "{t}.AR_Sommeil", "Article en sommeil.", OuiNon),
    ]);

    public static readonly IReadOnlyList<ObjetSage> Objets =
    [
        new("client", "Fiches clients : identité, adresse, commercial, encours autorisé.",
            "F_COMPTET b", "b.CT_Type = 0",
            [
                new("code", TypeChamp.Texte, "b.CT_Num", "Code tiers."),
                new("nom", TypeChamp.Texte, "b.CT_Intitule", "Raison sociale."),
                new("code_postal", TypeChamp.Texte, "b.CT_CodePostal", "Code postal (département : commence_par)."),
                new("ville", TypeChamp.Texte, "b.CT_Ville", "Ville."),
                new("pays", TypeChamp.Texte, "b.CT_Pays", "Pays ; souvent vide pour la France."),
                new("telephone", TypeChamp.Texte, "b.CT_Telephone", "Téléphone."),
                new("email", TypeChamp.Texte, "b.CT_EMail", "E-mail."),
                new("siret", TypeChamp.Texte, "b.CT_Siret", "SIRET."),
                new("tva_intracom", TypeChamp.Texte, "b.CT_Identifiant", "N° de TVA intracommunautaire."),
                new("compte_general", TypeChamp.Texte, "b.CG_NumPrinc", "Compte général de rattachement."),
                new("encours_autorise", TypeChamp.Montant, "b.CT_Encours", "Plafond d'encours autorisé (et non l'encours réel)."),
                new("sommeil", TypeChamp.Code, "b.CT_Sommeil", "Client en sommeil.", OuiNon),
                new("commercial.numero", TypeChamp.Entier, "b.CO_No", "N° du commercial de la fiche ; 0 = aucun."),
            ],
            [Commercial("b.CO_No")],
            ["code", "nom", "code_postal", "ville", "commercial.nom"], "code", false,
            ["Aucun chiffre d'affaires ici : interroger facture_vente, groupé par client.code et client.nom.",
             "Les clients en sommeil sont inclus : filtrer sommeil = non si la question porte sur les clients actifs."]),

        new("article", "Fiches articles : désignation, famille, prix, suivi de stock, nomenclature.",
            "F_ARTICLE b", null,
            [
                new("code", TypeChamp.Texte, "b.AR_Ref", "Référence article."),
                new("designation", TypeChamp.Texte, "b.AR_Design", "Désignation."),
                new("famille.code", TypeChamp.Texte, "b.FA_CodeFamille", "Code famille."),
                new("code_barre", TypeChamp.Texte, "b.AR_CodeBarre", "Code-barres."),
                new("prix_achat", TypeChamp.Montant, "b.AR_PrixAch", "Prix d'achat de la fiche."),
                new("prix_vente", TypeChamp.Montant, "b.AR_PrixVen", "Prix de vente de la fiche (HT ou TTC selon le paramétrage de l'article)."),
                new("coefficient", TypeChamp.Nombre, "b.AR_Coef", "Coefficient de vente."),
                new("suivi_stock", TypeChamp.Code, "b.AR_SuiviStock", "Mode de suivi du stock.",
                    new Dictionary<int, string> { [0] = "aucun", [1] = "sérialisé", [2] = "CMUP", [3] = "FIFO", [4] = "LIFO", [5] = "par lot" }),
                new("nomenclature", TypeChamp.Code, "b.AR_Nomencl", "Type de nomenclature déclarée.",
                    new Dictionary<int, string> { [0] = "aucune", [1] = "fabrication", [2] = "commerciale composé", [3] = "commerciale composant", [4] = "article lié" }),
                new("sommeil", TypeChamp.Code, "b.AR_Sommeil", "Article en sommeil.", OuiNon),
                new("date_modification", TypeChamp.Date, DateOpt("b.AR_DateModif"), "Dernière modification de la fiche."),
            ],
            [new("famille", "F_FAMILLE", "FA_CodeFamille", "b.FA_CodeFamille",
                [new("famille.nom", TypeChamp.Texte, "{t}.FA_Intitule", "Libellé de la famille.")], "{t}.FA_Type = 0")],
            ["code", "designation", "famille.code", "prix_achat", "prix_vente"], "code", false,
            ["Les quantités sont dans l'objet stock, pas ici.",
             "Nomenclature « aucune » ne prouve pas que l'article n'est pas fabriqué : voir sage_nomenclature."]),

        new("facture_vente", "Factures et avoirs clients, une ligne par document : dates, client, commercial, montants.",
            "F_DOCENTETE b", "b.DO_Domaine = 0 AND b.DO_Type IN (6, 7)",
            [
                new("numero", TypeChamp.Texte, "b.DO_Piece", "N° de pièce."),
                new("date", TypeChamp.Date, "b.DO_Date", "Date de facture."),
                new("reference", TypeChamp.Texte, "b.DO_Ref", "Référence saisie."),
                new("client.code", TypeChamp.Texte, "b.DO_Tiers", "Code du client."),
                new("montant_ht", TypeChamp.Montant, "b.DO_TotalHT", "Total HT ; négatif pour un avoir ou un retour."),
                new("montant_ttc", TypeChamp.Montant, "b.DO_TotalTTC", "Total TTC ; négatif pour un avoir ou un retour."),
                new("etat", TypeChamp.Code, "b.DO_Type", "Facture comptabilisée ou non.",
                    new Dictionary<int, string> { [6] = "non comptabilisée", [7] = "comptabilisée" }),
                new("nature", TypeChamp.Code, "b.DO_Provenance", "Nature du document.",
                    new Dictionary<int, string> { [0] = "facture", [1] = "retour", [2] = "avoir", [3] = "ticket", [4] = "rectificative" }),
                new("commercial.numero", TypeChamp.Entier, "b.CO_No", "N° du commercial du document ; 0 = aucun."),
                new("depot.numero", TypeChamp.Entier, "b.DE_No", "N° du dépôt."),
            ],
            [Client("b.DO_Tiers"), Commercial("b.CO_No"), Depot("b.DE_No")],
            ["numero", "date", "client.code", "client.nom", "montant_ht", "montant_ttc", "nature"], "date", true,
            ["Avoirs et retours sont inclus et déjà négatifs : la somme donne le chiffre d'affaires net. « nombre » les compte aussi ; filtrer nature = facture pour ne compter que les factures.",
             "Total issu de la gestion commerciale : il peut différer du CA comptable (sage_chiffre_affaires).",
             "Ni règlement ni impayé ici : utiliser les outils de comptabilité clients.",
             "Pas de détail par article ici : interroger ligne_facture_vente."]),

        new("ligne_facture_vente", "Détail des factures et avoirs clients, une ligne par article vendu : quantité, prix, montant, client.",
            "F_DOCLIGNE b", "b.DO_Domaine = 0 AND b.DO_Type IN (6, 7)",
            [
                new("numero", TypeChamp.Texte, "b.DO_Piece", "N° de la facture."),
                new("date", TypeChamp.Date, "b.DO_Date", "Date de la facture."),
                new("client.code", TypeChamp.Texte, "b.CT_Num", "Code du client."),
                new("article.code", TypeChamp.Texte, "b.AR_Ref", "Référence de l'article vendu ; vide pour un commentaire ou une ligne libre."),
                new("designation", TypeChamp.Texte, "b.DL_Design", "Désignation imprimée sur la ligne (peut différer de article.designation)."),
                new("quantite", TypeChamp.Nombre, "b.DL_Qte", "Quantité facturée ; négative pour un avoir ou un retour."),
                new("prix_unitaire", TypeChamp.Montant, "b.DL_PrixUnitaire", "Prix unitaire HT avant remise."),
                new("montant_ht", TypeChamp.Montant, "b.DL_MontantHT", "Montant HT de la ligne, remises de ligne déduites ; négatif pour un avoir ou un retour."),
                new("montant_ttc", TypeChamp.Montant, "b.DL_MontantTTC", "Montant TTC de la ligne ; négatif pour un avoir ou un retour."),
                new("etat", TypeChamp.Code, "b.DO_Type", "Facture comptabilisée ou non.",
                    new Dictionary<int, string> { [6] = "non comptabilisée", [7] = "comptabilisée" }),
                new("commercial.numero", TypeChamp.Entier, "b.CO_No", "N° du commercial de la ligne ; 0 = aucun."),
                new("depot.numero", TypeChamp.Entier, "b.DE_No", "N° du dépôt."),
            ],
            [Article("b.AR_Ref"), Client("b.CT_Num"), Commercial("b.CO_No"), Depot("b.DE_No")],
            ["numero", "date", "client.nom", "article.code", "designation", "quantite", "montant_ht"], "date", true,
            ["Une facture compte plusieurs lignes : « nombre » compte des lignes, pas des factures. Pour des totaux sans notion d'article, préférer facture_vente, plus rapide.",
             "Pour un classement d'articles, filtrer article.code non_vide (commentaires et lignes libres) et grouper par article.code et article.designation, pas par designation.",
             "Frais de port et prestations sont souvent des articles comme les autres : le signaler, ou les écarter par article.famille ou article.code.",
             "Ni coût ni marge : le prix de revient n'est renseigné que sur une partie des lignes, une marge calculée dessus serait fausse.",
             "Toujours filtrer sur date si la question le permet : c'est la plus grosse table de Sage."]),

        new("commande_vente", "Commandes clients encore présentes dans Sage, une ligne par commande.",
            "F_DOCENTETE b", "b.DO_Domaine = 0 AND b.DO_Type = 1",
            [
                new("numero", TypeChamp.Texte, "b.DO_Piece", "N° de pièce."),
                new("date", TypeChamp.Date, "b.DO_Date", "Date de commande."),
                new("date_livraison", TypeChamp.Date, DateOpt("b.DO_DateLivr"), "Date de livraison prévue ; vide si non saisie."),
                new("reference", TypeChamp.Texte, "b.DO_Ref", "Référence saisie."),
                new("client.code", TypeChamp.Texte, "b.DO_Tiers", "Code du client."),
                new("montant_ht", TypeChamp.Montant, "b.DO_TotalHT", "Total HT de la commande."),
                new("montant_ttc", TypeChamp.Montant, "b.DO_TotalTTC", "Total TTC de la commande."),
                new("statut", TypeChamp.Code, "b.DO_Statut", "Statut de saisie.",
                    new Dictionary<int, string> { [0] = "saisi", [1] = "confirmé", [2] = "accepté", [3] = "à traiter" }),
                new("cloturee", TypeChamp.Code, "b.DO_Cloture", "Commande soldée.", OuiNon),
                new("commercial.numero", TypeChamp.Entier, "b.CO_No", "N° du commercial du document ; 0 = aucun."),
                new("depot.numero", TypeChamp.Entier, "b.DE_No", "N° du dépôt."),
            ],
            [Client("b.DO_Tiers"), Commercial("b.CO_No"), Depot("b.DE_No")],
            ["numero", "date", "date_livraison", "client.code", "client.nom", "montant_ht", "statut"], "date", true,
            ["Sage supprime une commande entièrement transformée en livraison ou facture : ne pas s'en servir pour un historique des commandes reçues.",
             "Pour le carnet en cours, filtrer cloturee = non."]),

        new("ligne_commande_vente", "Détail des commandes clients encore présentes dans Sage, une ligne par article commandé.",
            "F_DOCLIGNE b", "b.DO_Domaine = 0 AND b.DO_Type = 1",
            [
                new("numero", TypeChamp.Texte, "b.DO_Piece", "N° de la commande."),
                new("date", TypeChamp.Date, "b.DO_Date", "Date de la commande."),
                new("date_livraison", TypeChamp.Date, DateOpt("b.DO_DateLivr"), "Date de livraison prévue de la ligne ; vide si non saisie."),
                new("client.code", TypeChamp.Texte, "b.CT_Num", "Code du client."),
                new("article.code", TypeChamp.Texte, "b.AR_Ref", "Référence de l'article commandé ; vide pour un commentaire ou une ligne libre."),
                new("designation", TypeChamp.Texte, "b.DL_Design", "Désignation imprimée sur la ligne."),
                new("quantite", TypeChamp.Nombre, "b.DL_Qte", "Quantité restant sur la commande."),
                new("prix_unitaire", TypeChamp.Montant, "b.DL_PrixUnitaire", "Prix unitaire HT avant remise."),
                new("montant_ht", TypeChamp.Montant, "b.DL_MontantHT", "Montant HT de la ligne, remises de ligne déduites."),
                new("commercial.numero", TypeChamp.Entier, "b.CO_No", "N° du commercial de la ligne ; 0 = aucun."),
                new("depot.numero", TypeChamp.Entier, "b.DE_No", "N° du dépôt."),
            ],
            [Article("b.AR_Ref"), Client("b.CT_Num"), Commercial("b.CO_No"), Depot("b.DE_No")],
            ["numero", "date", "client.nom", "article.code", "designation", "quantite", "montant_ht"], "date", true,
            ["Sage supprime une commande entièrement transformée en livraison ou facture : ne pas s'en servir pour un historique des commandes reçues.",
             "Les commandes soldées ne sont pas distinguées ici : pour le carnet en cours, vérifier avec commande_vente (cloturee = non).",
             "« nombre » compte des lignes, pas des commandes."]),

        new("stock", "Stock par article et par dépôt : quantités, réservé, attendu, seuils, valeur.",
            "F_ARTSTOCK b", null,
            [
                new("article.code", TypeChamp.Texte, "b.AR_Ref", "Référence article."),
                new("depot.numero", TypeChamp.Entier, "b.DE_No", "N° du dépôt."),
                new("quantite", TypeChamp.Nombre, "b.AS_QteSto", "Stock physique."),
                new("reserve", TypeChamp.Nombre, "b.AS_QteRes", "Réservé : commandes clients et composants des ordres de fabrication."),
                new("attendu", TypeChamp.Nombre, "b.AS_QteCom", "Attendu : commandes fournisseurs et fabrications en cours."),
                new("disponible", TypeChamp.Nombre, "(b.AS_QteSto - b.AS_QteRes)", "Stock physique moins réservé."),
                new("mini", TypeChamp.Nombre, "b.AS_QteMini", "Stock minimum ; 0 = non défini."),
                new("maxi", TypeChamp.Nombre, "b.AS_QteMaxi", "Stock maximum ; 0 = non défini."),
                new("marge_sur_mini", TypeChamp.Nombre, "(b.AS_QteSto - b.AS_QteRes - b.AS_QteMini)", "Disponible moins minimum ; négatif = sous le seuil."),
                new("valeur", TypeChamp.Montant, "b.AS_MontSto", "Valeur du stock (CMUP) ; souvent nulle."),
            ],
            [Article("b.AR_Ref"), Depot("b.DE_No")],
            ["article.code", "article.designation", "depot.nom", "quantite", "reserve", "attendu", "disponible"], "article.code", false,
            ["Une ligne par dépôt : pour le total d'un article, grouper par article.code et demander somme:quantite.",
             "Un article sans aucune ligne de stock n'apparaît pas.",
             "Le détail par taille ou couleur n'est pas ici : voir sage_nomenclature.",
             "Les réservations contiennent déjà les besoins des ordres de fabrication : ne pas les déduire à nouveau."]),

        // Peu d'ordres en cours, et les entêtes (seules à porter la date prévue fiable) pilotent la boucle : la jointure
        // sur DO_Piece, proscrite ailleurs, reste bornée. LEFT : un ordre sans ligne de composé doit rester visible.
        new("ordre_fabrication", "Fabrications en cours (préparations et ordres), une ligne par article à fabriquer.",
            "F_DOCENTETE b LEFT LOOP JOIN F_DOCLIGNE l ON l.DO_Domaine = 2 AND l.DO_Type = b.DO_Type AND l.DO_Piece = b.DO_Piece " +
            "AND l.AR_RefCompose <> '' AND l.AR_Ref = l.AR_RefCompose",
            "b.DO_Domaine = 2 AND b.DO_Type IN (24, 25)",
            [
                new("numero", TypeChamp.Texte, "b.DO_Piece", "N° de l'ordre."),
                new("type", TypeChamp.Code, "b.DO_Type", "Type de document.",
                    new Dictionary<int, string> { [24] = "préparation", [25] = "ordre" }),
                new("date", TypeChamp.Date, "b.DO_Date", "Date de création."),
                new("date_prevue", TypeChamp.Date, DateOpt("b.DO_DateLivr"), "Date de fabrication prévue ; vide si non saisie."),
                new("reference", TypeChamp.Texte, "b.DO_Ref", "Référence saisie."),
                new("article.code", TypeChamp.Texte, "l.AR_Ref", "Article à fabriquer ; vide si l'ordre n'en déclare pas."),
                new("quantite", TypeChamp.Nombre, "l.DL_Qte", "Quantité à fabriquer."),
                new("depot.numero", TypeChamp.Entier, "b.DE_No", "N° du dépôt."),
            ],
            [Article("l.AR_Ref"), Depot("b.DE_No")],
            ["numero", "type", "date", "date_prevue", "article.code", "article.designation", "quantite"], "date_prevue", false,
            ["Un ordre terminé disparaît : pour l'historique, utiliser sage_fabrications.",
             "Un ordre encore présent peut être déjà servi en totalité : vérifier avec sage_faisabilite_fabrication (piece).",
             "« nombre » compte des lignes : un ordre qui fabrique plusieurs articles compte plusieurs fois.",
             "Pas de composants ici : voir sage_ordre_fabrication_detail et sage_besoins_composants."],
            OutilRequis: "sage_ordres_fabrication_en_cours"),
    ];

    public static ObjetSage Objet(string? nom)
        => Objets.FirstOrDefault(o => string.Equals(o.Nom, nom?.Trim(), StringComparison.OrdinalIgnoreCase))
           ?? throw new RequeteInvalideException(
               $"Objet inconnu : '{nom}'. Objets disponibles : {string.Join(", ", Objets.Select(o => o.Nom))}.");

    public static (ChampSage Champ, LienSage? Lien) Champ(ObjetSage objet, string? nom)
    {
        bool Egal(ChampSage c) => string.Equals(c.Nom, nom?.Trim(), StringComparison.OrdinalIgnoreCase);
        if (objet.Champs.FirstOrDefault(Egal) is { } local) return (local, null);
        foreach (var lien in objet.Liens)
            if (lien.Champs.FirstOrDefault(Egal) is { } distant) return (distant, lien);
        var noms = objet.Champs.Concat(objet.Liens.SelectMany(l => l.Champs)).Select(c => c.Nom);
        throw new RequeteInvalideException(
            $"Champ inconnu pour {objet.Nom} : '{nom}'. Champs disponibles : {string.Join(", ", noms)}.");
    }
}

/// <summary>Requête refusée ; le message est destiné à l'appelant, pour qu'il se corrige.</summary>
public sealed class RequeteInvalideException(string message) : Exception(message);
