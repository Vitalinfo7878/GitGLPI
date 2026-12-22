using System.Net.Mail;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using ParcInfo.Web.Data;
using ParcInfo.Web.Domain;

namespace ParcInfo.Web.Services;

public sealed class OptionsDemandes
{
    /// <summary>Boîtes qui reçoivent chaque nouvelle demande avec les boutons « Valider » / « Refuser ».</summary>
    public string[] Destinataires { get; set; } = [];
    /// <summary>
    /// Valideurs de la configuration : repris une fois sur la page « Droits », qui fait foi ensuite ;
    /// utilisés pour les mails seulement si aucun valideur n'y est défini.
    /// </summary>
    public string[] Valideurs { get; set; } = [];
    /// <summary>Premier numéro attribué (suite de la feuille ETAT DEMANDES).</summary>
    public int PremierNumero { get; set; } = 1;
    /// <summary>Une demande ni validée ni refusée depuis ce nombre de jours est relancée auprès des valideurs (puis à nouveau à chaque délai).</summary>
    public int DelaiRelanceJours { get; set; } = 7;
    /// <summary>Personnes du service informatique qui prennent en charge les demandes (choix « Pris en charge par »).</summary>
    public string[] Intervenants { get; set; } = [];
}

/// <summary>Réponses au formulaire de demande, avec les mêmes obligations que le formulaire Microsoft Forms.</summary>
public sealed class FormulaireDemande
{
    public const string Autre = "Autre";
    public const string MessageObligatoire = "Cette question est obligatoire.";
    public const int LongueurRaison = 4000;

    public string? DemandeurNom { get; set; }
    public HashSet<string> Objets { get; set; } = [];
    public string? ObjetAutre { get; set; }
    /// <summary>Un des choix de <see cref="Demande.ChoixConcerne"/>, ou <see cref="Autre"/>.</summary>
    public string? Concerne { get; set; }
    public string? ConcerneAutre { get; set; }
    public string? AdresseMailACreer { get; set; }
    public string? Raison { get; set; }
    public string? AdresseLivraison { get; set; }
    public string? DestinataireLivraison { get; set; }
    public string? DemandeurEmail { get; set; }
    public string? DemandeurTelephone { get; set; }
    public DateTime? Echeance { get; set; }
    /// <summary>Erreurs par champ (nom de propriété → message). Vide si le formulaire est complet.</summary>
    public Dictionary<string, string> Valider()
    {
        var e = new Dictionary<string, string>();
        void Obligatoire(string champ, string? valeur)
        {
            if (string.IsNullOrWhiteSpace(valeur)) e[champ] = MessageObligatoire;
        }

        Obligatoire(nameof(DemandeurNom), DemandeurNom);
        if (Objets.Count == 0) e[nameof(Objets)] = MessageObligatoire;
        else if (Objets.Contains(Autre) && string.IsNullOrWhiteSpace(ObjetAutre)) e[nameof(ObjetAutre)] = "Précisez « Autre ».";
        if (string.IsNullOrWhiteSpace(Concerne)) e[nameof(Concerne)] = MessageObligatoire;
        else if (Concerne == Autre && string.IsNullOrWhiteSpace(ConcerneAutre)) e[nameof(ConcerneAutre)] = "Précisez « Autre ».";
        if (!string.IsNullOrWhiteSpace(AdresseMailACreer) && !EmailValide(AdresseMailACreer))
            e[nameof(AdresseMailACreer)] = "Adresse mail invalide.";
        Obligatoire(nameof(Raison), Raison);
        Obligatoire(nameof(AdresseLivraison), AdresseLivraison);
        Obligatoire(nameof(DemandeurEmail), DemandeurEmail);
        if (!e.ContainsKey(nameof(DemandeurEmail)) && !EmailValide(DemandeurEmail!)) e[nameof(DemandeurEmail)] = "Adresse mail invalide.";
        Obligatoire(nameof(DemandeurTelephone), DemandeurTelephone);
        if (!e.ContainsKey(nameof(DemandeurTelephone)) && Regex.Replace(DemandeurTelephone!, @"\D", "").Length < 10)
            e[nameof(DemandeurTelephone)] = "Numéro de téléphone incomplet (10 chiffres minimum).";
        if (Echeance is { } d && d.Date < DateTime.Today) e[nameof(Echeance)] = "L'échéance ne peut pas être dans le passé.";
        foreach (var (champ, valeur, max) in new (string, string?, int)[]
        {
            (nameof(DemandeurNom), DemandeurNom, 200), (nameof(ObjetAutre), ObjetAutre, 200), (nameof(ConcerneAutre), ConcerneAutre, 200),
            (nameof(AdresseMailACreer), AdresseMailACreer, 200), (nameof(Raison), Raison, LongueurRaison),
            (nameof(AdresseLivraison), AdresseLivraison, 400), (nameof(DestinataireLivraison), DestinataireLivraison, 200),
            (nameof(DemandeurEmail), DemandeurEmail, 200), (nameof(DemandeurTelephone), DemandeurTelephone, 50),
        })
            if (valeur?.Trim().Length > max && !e.ContainsKey(champ)) e[champ] = $"Réponse trop longue ({max} caractères maximum).";
        return e;
    }

    internal static bool EmailValide(string s) =>
        MailAddress.TryCreate(s.Trim(), out var a) && a.Address.Equals(s.Trim(), StringComparison.OrdinalIgnoreCase) && a.Host.Contains('.');

    /// <summary>Objets dans l'ordre du formulaire, « Autre » remplacé par la précision saisie.</summary>
    public string ObjetsTexte() => string.Join(" ; ",
        Demande.ChoixObjet.Where(Objets.Contains)
            .Concat(Objets.Contains(Autre) && !string.IsNullOrWhiteSpace(ObjetAutre) ? [$"Autre : {ObjetAutre.Trim()}"] : []));

    public string ConcerneTexte() => Concerne == Autre ? $"Autre : {ConcerneAutre?.Trim()}" : Concerne ?? "";
}

public sealed class ErreurFormulaire(Dictionary<string, string> erreurs) : Exception("Le formulaire est incomplet.")
{
    public Dictionary<string, string> Erreurs { get; } = erreurs;
}

public sealed record ResultatDemande(Demande Demande, string? AvertissementCourriel);

public sealed class ServiceDemandes(
    IDbContextFactory<ParcDbContext> dbFactory, ServiceNotifications notifications, OptionsDemandes options, ILogger<ServiceDemandes> log,
    GenerateurFiche? generateur = null)
{
    public async Task<ResultatDemande> CreerAsync(FormulaireDemande f, Utilisateur auteur, CancellationToken ct = default)
    {
        if (auteur.EstSite) throw new ErreurMetier("Les comptes de site ne peuvent pas faire de demande informatique : créez un ticket.");
        // Le mail du demandeur est toujours celui du compte connecté (non modifiable dans le formulaire)
        f.DemandeurEmail = auteur.Email;
        return await EnregistrerAsync(f, auteur, auteur.ToutesAdresses, null, ct);
    }

    /// <summary>Réponses du formulaire pré-remplies depuis un ticket (demandeur, lieu, problème, matériel concerné).</summary>
    public static FormulaireDemande DepuisTicket(Ticket t)
    {
        var raison = $"Ticket n° {t.Numero} : {t.Titre}\n{t.Description}" + (string.IsNullOrWhiteSpace(t.Diagnostic) ? "" : $"\nDiagnostic : {t.Diagnostic}");
        var f = new FormulaireDemande
        {
            DemandeurNom = t.DemandeurNom, DemandeurEmail = t.DemandeurEmail, DemandeurTelephone = t.DemandeurTelephone, AdresseLivraison = t.Lieu,
            Raison = raison.Length > FormulaireDemande.LongueurRaison ? raison[..FormulaireDemande.LongueurRaison] : raison,
        };
        var objet = t.Materiel?.Type switch
        {
            TypeMateriel.PcPortable => "PC portable",
            TypeMateriel.PcFixe => t.Materiel.SiteId is null ? "PC fixe (Siège / DR)" : "PC fixe (site)",
            TypeMateriel.Ecran => "Ecran",
            TypeMateriel.Imprimante => "Imprimante",
            _ => t.Categorie switch { CategorieTicket.Ecran => "Ecran", CategorieTicket.Imprimante => "Imprimante", _ => null },
        };
        if (objet is not null) f.Objets.Add(objet);
        // Matériel de l'inventaire en panne : c'est un remplacement
        if (t.MaterielId is not null) f.Concerne = Demande.Remplacement;
        return f;
    }

    /// <summary>
    /// Le service informatique transforme un ticket en demande informatique : même circuit qu'une demande (validation, mails,
    /// rapatriement de l'ancien matériel pour un remplacement), au nom du demandeur du ticket, qui est clos avec le lien vers la demande.
    /// </summary>
    public async Task<ResultatDemande> CreerDepuisTicketAsync(int ticketId, FormulaireDemande f, Utilisateur u, CancellationToken ct = default)
    {
        if (!u.EstGestionnaire) throw new ErreurMetier("Réservé au service informatique.");
        await using (var db = await dbFactory.CreateDbContextAsync(ct))
        {
            var t = await db.Tickets.AsNoTracking().FirstOrDefaultAsync(x => x.Id == ticketId, ct) ?? throw new ErreurMetier("Ticket introuvable.");
            if (t.Interne) throw new ErreurMetier("Un ticket interne (rapatriement) ne peut pas devenir une demande.");
            if (!t.EstOuvert) throw new ErreurMetier("Ce ticket est déjà résolu ou clos.");
            if (await db.Demandes.AnyAsync(d => d.TicketOrigineId == ticketId, ct)) throw new ErreurMetier("Ce ticket a déjà été transformé en demande.");
            f.DemandeurEmail = t.DemandeurEmail;
        }
        return await EnregistrerAsync(f, u, [f.DemandeurEmail!], ticketId, ct);
    }

    private async Task<ResultatDemande> EnregistrerAsync(FormulaireDemande f, Utilisateur auteur, IReadOnlyCollection<string> adressesDemandeur, int? ticketId,
        CancellationToken ct)
    {
        var erreurs = f.Valider();
        if (erreurs.Count > 0) throw new ErreurFormulaire(erreurs);

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var maintenant = DateTime.UtcNow;
        var d = new Demande
        {
            CreeLe = maintenant,
            ModifieLe = maintenant,
            SaisiePar = auteur.Email,
            DemandeurNom = f.DemandeurNom!.Trim(),
            Objets = f.ObjetsTexte(),
            Concerne = f.ConcerneTexte(),
            AdresseMailACreer = Vide(f.AdresseMailACreer)?.ToLowerInvariant(),
            Raison = f.Raison!.Trim(),
            AdresseLivraison = f.AdresseLivraison!.Trim(),
            DestinataireLivraison = Vide(f.DestinataireLivraison),
            DemandeurEmail = f.DemandeurEmail!.Trim().ToLowerInvariant(),
            DemandeurTelephone = f.DemandeurTelephone!.Trim(),
            Echeance = f.Echeance is { } e ? DateOnly.FromDateTime(e) : null,
            StatutValidation = StatutValidation.EnAttente,
            TicketOrigineId = ticketId,
        };
        var ticket = ticketId is { } tid ? await db.Tickets.Include(x => x.Messages).Include(x => x.Materiel).FirstAsync(x => x.Id == tid, ct) : null;
        // Remplacement : ancien matériel retrouvé dans l'inventaire (du demandeur ou du site de livraison, du type demandé) ;
        // depuis un ticket, le matériel du ticket est l'ancien matériel de son type
        var anciens = d.EstRemplacement ? await ServiceTickets.AnciensMaterielsAsync(db, d, adressesDemandeur, ct) : [];
        if (ticket?.Materiel is { } enPanne)
            anciens = anciens.Select(a => a.Type == enPanne.Type ? a with { Materiel = enPanne, Possibles = [] } : a).ToList();
        NoterAnciens(d, anciens);

        // Numérotation à la suite (avec une nouvelle tentative si deux demandes arrivent en même temps)
        for (var essai = 0; ; essai++)
        {
            var max = await db.Demandes.MaxAsync(x => (int?)x.Numero, ct) ?? 0;
            d.Numero = Math.Max(max + 1, options.PremierNumero);
            db.Demandes.Add(d);
            try
            {
                await db.SaveChangesAsync(ct);
                break;
            }
            catch (DbUpdateException) when (essai < 3)
            {
                db.Entry(d).State = EntityState.Detached;
            }
        }

        db.Journal.Add(new Journal { Date = maintenant, Utilisateur = auteur.Signature, Action = "Nouvelle demande",
            Details = $"n° {d.Numero} – {d.Objets}{(ticket is null ? "" : $" (ticket n° {ticket.Numero} transformé)")}" });
        if (ticket is not null) ServiceTickets.FermerPourDemande(ticket, d, auteur, maintenant);
        await db.SaveChangesAsync(ct);
        // Remplacement : un ticket interne par ancien matériel (par type demandé), pour suivre son rapatriement jusqu'à son devenir
        foreach (var ancien in anciens)
            await ServiceTickets.CreerTicketRapatriementAsync(db, d, ancien, ct);

        var avertissements = new List<string>();
        try { await notifications.NouvelleDemandeAsync(d, options.Destinataires, await ValideursAsync(db, ct), ct); }
        catch (Exception ex) { log.LogError(ex, "Courriel de nouvelle demande"); avertissements.Add(ex.Message); }
        try { await notifications.AccuseReceptionDemandeAsync(d, ct); }
        catch (Exception ex) { log.LogError(ex, "Accusé de réception de demande"); avertissements.Add(ex.Message); }

        return new ResultatDemande(d, avertissements.Count == 0 ? null : string.Join(" ", avertissements));
    }

    /// <summary>Peut voir la demande : son auteur / demandeur, les valideurs et l'informatique.</summary>
    public static bool PeutVoir(Utilisateur u, Demande d) => u.VoitToutesLesDemandes || u.AEmail(d.SaisiePar) || u.AEmail(d.DemandeurEmail);

    /// <summary>Échanges internes de la demande : réservés au valideur et au service informatique, jamais au demandeur.</summary>
    public async Task<List<MessageDemande>> ListerMessagesAsync(int demandeId, Utilisateur u, CancellationToken ct = default)
    {
        if (!u.VoitToutesLesDemandes) return [];
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        return await db.MessagesDemandes.AsNoTracking().Where(m => m.DemandeId == demandeId).OrderBy(m => m.Le).ThenBy(m => m.Id).ToListAsync(ct);
    }

    /// <summary>
    /// Le valideur peut commenter une demande en attente sans la trancher, tant que personne ne lui a répondu ;
    /// une fois que le service informatique a répondu, il doit valider ou refuser (son commentaire accompagne alors la décision).
    /// </summary>
    public static bool ValideurDoitDecider(Utilisateur u, Demande d, IEnumerable<MessageDemande> messages) =>
        u.EstValideur && !u.EstGestionnaire && d.StatutValidation == StatutValidation.EnAttente && messages.Any(m => !u.AEmail(m.AuteurEmail));

    /// <summary>
    /// Message interne (ex. « Validez-vous ? ») : enregistré sur la demande et envoyé par mail aux autres destinataires
    /// des demandes (service informatique, valideurs), qui répondent depuis la demande.
    /// </summary>
    public async Task<ResultatDemande> AjouterMessageAsync(Guid idPublic, string? texte, Utilisateur u, CancellationToken ct = default)
    {
        if (!u.VoitToutesLesDemandes) throw new ErreurMetier("Réservé au valideur et au service informatique.");
        if (string.IsNullOrWhiteSpace(texte)) throw new ErreurMetier("Écrivez votre message.");
        if (texte.Trim().Length > 4000) throw new ErreurMetier("Message trop long (4000 caractères maximum).");

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var d = await db.Demandes.FirstOrDefaultAsync(x => x.IdPublic == idPublic, ct) ?? throw new ErreurMetier("Demande introuvable.");
        if (ValideurDoitDecider(u, d, await db.MessagesDemandes.Where(x => x.DemandeId == d.Id).ToListAsync(ct)))
            throw new ErreurMetier("Le service informatique vous a répondu : validez ou refusez la demande (vous pouvez joindre un commentaire).");
        var m = new MessageDemande { DemandeId = d.Id, Le = DateTime.UtcNow, Auteur = u.Nom, AuteurEmail = u.Email, Texte = texte.Trim() };
        db.MessagesDemandes.Add(m);
        db.Journal.Add(new Journal { Date = m.Le, Utilisateur = u.Signature, Action = "Échange interne sur une demande", Details = $"n° {d.Numero}" });
        await db.SaveChangesAsync(ct);

        string? avertissement = null;
        try { await notifications.MessageDemandeAsync(d, m, options.Destinataires.Concat(await ValideursAsync(db, ct)).Where(x => !u.AEmail(x)), ct); }
        catch (Exception ex) { log.LogError(ex, "Courriel d'échange interne"); avertissement = ex.Message; }
        return new ResultatDemande(d, avertissement);
    }

    /// <summary>
    /// Validation ou refus, avec un commentaire facultatif réservé aux gestionnaires et valideurs.
    /// Le demandeur n'est pas prévenu automatiquement (le service informatique l'informe) ; les autres destinataires des demandes reçoivent la décision.
    /// </summary>
    public async Task<ResultatDemande> DeciderAsync(Guid idPublic, bool valider, string? commentaire, Utilisateur u, CancellationToken ct = default)
    {
        if (!u.EstValideur) throw new ErreurMetier("Vous n'êtes pas autorisé à valider les demandes.");

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var d = await db.Demandes.FirstOrDefaultAsync(x => x.IdPublic == idPublic, ct) ?? throw new ErreurMetier("Demande introuvable.");
        if (d.StatutValidation != StatutValidation.EnAttente)
            throw new ErreurMetier($"Cette demande a déjà été {d.StatutValidation.Libelle().ToLowerInvariant()} par {d.DecisionPar} le {d.DecisionLe?.ToLocalTime():dd/MM/yyyy à HH:mm}.");

        var maintenant = DateTime.UtcNow;
        d.StatutValidation = valider ? StatutValidation.Validee : StatutValidation.Refusee;
        d.StatutRealisation = StatutRealisation.AFaire;
        d.DecisionLe = maintenant;
        d.DecisionPar = u.Nom;
        d.DecisionParEmail = u.Email;
        d.CommentaireDecision = Vide(commentaire);
        d.ModifieLe = maintenant;

        // Mise à jour conditionnelle : si deux valideurs cliquent en même temps, seule la première décision compte.
        var modifiees = await db.Demandes
            .Where(x => x.Id == d.Id && x.StatutValidation == StatutValidation.EnAttente)
            .ExecuteUpdateAsync(x => x
                .SetProperty(p => p.StatutValidation, d.StatutValidation)
                .SetProperty(p => p.StatutRealisation, d.StatutRealisation)
                .SetProperty(p => p.DecisionLe, d.DecisionLe)
                .SetProperty(p => p.DecisionPar, d.DecisionPar)
                .SetProperty(p => p.DecisionParEmail, d.DecisionParEmail)
                .SetProperty(p => p.CommentaireDecision, d.CommentaireDecision)
                .SetProperty(p => p.ModifieLe, d.ModifieLe), ct);
        if (modifiees == 0)
            throw new ErreurMetier("Cette demande vient d'être traitée par quelqu'un d'autre : rechargez la page.");
        db.Journal.Add(new Journal { Date = maintenant, Utilisateur = u.Signature, Action = valider ? "Demande validée" : "Demande refusée", Details = $"n° {d.Numero}" });
        await ServiceTickets.NoterSurTicketsDeLaDemandeAsync(db, d.Id, u, maintenant,
            valider ? $"Demande n° {d.Numero} validée par {u.Nom} : le remplacement va avoir lieu." : $"Demande n° {d.Numero} refusée par {u.Nom} : pas de remplacement, aucun matériel à rapatrier.",
            fermer: !valider, ct);
        await db.SaveChangesAsync(ct);

        string? avertissement = null;
        try { await notifications.DecisionDemandeAsync(d, options.Destinataires.Where(x => !u.AEmail(x)), ct); }
        catch (Exception ex) { log.LogError(ex, "Courriel de décision"); avertissement = ex.Message; }
        return new ResultatDemande(d, avertissement);
    }

    /// <summary>
    /// Réouvre une demande refusée (par erreur, ou à revoir) : elle repasse « En attente de validation » et les valideurs
    /// reçoivent de nouveau les boutons Valider / Refuser. Le refus précédent reste dans les échanges internes ;
    /// les rapatriements fermés par ce refus sont rouverts.
    /// </summary>
    public async Task<ResultatDemande> ReouvrirAsync(Guid idPublic, string? motif, Utilisateur u, CancellationToken ct = default)
    {
        if (!u.EstValideur && !u.EstGestionnaire) throw new ErreurMetier("Réservé aux valideurs et au service informatique.");
        if (motif?.Trim().Length > 2000) throw new ErreurMetier("Motif trop long (2000 caractères maximum).");
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var d = await db.Demandes.FirstOrDefaultAsync(x => x.IdPublic == idPublic, ct) ?? throw new ErreurMetier("Demande introuvable.");
        if (d.StatutValidation != StatutValidation.Refusee) throw new ErreurMetier("Seule une demande refusée peut être réouverte.");

        var maintenant = DateTime.UtcNow;
        var refus = $"refusée par {d.DecisionPar} le {d.DecisionLe?.ToLocalTime():dd/MM/yyyy}"
            + (string.IsNullOrWhiteSpace(d.CommentaireDecision) ? "" : $" (« {d.CommentaireDecision} »)");
        // Le refus reste visible dans les échanges internes
        db.MessagesDemandes.Add(new MessageDemande
        {
            DemandeId = d.Id, Le = maintenant, Auteur = u.Nom, AuteurEmail = u.Email,
            Texte = $"Demande réouverte : elle avait été {refus}." + (Vide(motif) is { } m ? $" Motif : {m}" : ""),
        });
        d.StatutValidation = StatutValidation.EnAttente;
        d.StatutRealisation = StatutRealisation.AFaire;
        (d.DecisionLe, d.DecisionPar, d.DecisionParEmail, d.CommentaireDecision) = (null, null, null, null);
        d.ModifieLe = maintenant;
        db.Journal.Add(new Journal { Date = maintenant, Utilisateur = u.Signature, Action = "Demande réouverte", Details = $"n° {d.Numero} : avait été {refus}" });

        // Rapatriements fermés par le refus : de nouveau en cours
        var prefixe = $"Demande n° {d.Numero} refusée";
        foreach (var t in await db.Tickets.Include(x => x.Messages).Where(x => x.DemandeId == d.Id && x.Interne && x.Statut == StatutTicket.Clos).ToListAsync(ct))
        {
            if (t.Solution?.StartsWith(prefixe, StringComparison.Ordinal) != true) continue;
            t.Solution = null;
            ServiceTickets.ChangerStatut(t, StatutTicket.EnCours, u, maintenant, $"Demande n° {d.Numero} réouverte");
            t.ModifieLe = maintenant;
        }
        await db.SaveChangesAsync(ct);

        string? avertissement = null;
        try { await notifications.NouvelleDemandeAsync(d, [], (await ValideursAsync(db, ct)).Where(x => !u.AEmail(x)), ct, reouverte: true); }
        catch (Exception ex) { log.LogError(ex, "Courriel de réouverture"); avertissement = ex.Message; }
        return new ResultatDemande(d, avertissement);
    }

    /// <summary>
    /// Bouton « Envoyer » : prévient le demandeur que le matériel est parti (réception sous 2 à 3 jours ouvrés)
    /// et passe la demande « En cours d'envoi ».
    /// </summary>
    public async Task<ResultatDemande> NotifierEnvoiAsync(int id, Utilisateur u, CancellationToken ct = default)
    {
        if (!u.EstGestionnaire) throw new ErreurMetier("Réservé au service informatique.");
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var d = await db.Demandes.Include(x => x.Materiels).FirstAsync(x => x.Id == id, ct);
        if (d.StatutValidation != StatutValidation.Validee) throw new ErreurMetier("Seule une demande validée peut être envoyée.");
        if (d.StatutRealisation is StatutRealisation.Realisee or StatutRealisation.Annulee)
            throw new ErreurMetier($"La demande est déjà « {d.StatutRealisation.Libelle()} ».");
        // L'envoi termine la demande : comme pour « Réalisée », le matériel attribué doit être rattaché
        if (d.Materiels.Count == 0 && ServiceTickets.TypesDemandes(d).Count > 0)
            throw new ErreurMetier("Indiquez d'abord le matériel attribué puis « Enregistrer » : la demande passe « Réalisée » à l'envoi.");

        var maintenant = DateTime.UtcNow;
        d.StatutRealisation = StatutRealisation.Realisee;
        d.RealiseeLe ??= maintenant;
        d.EnvoiNotifieLe = maintenant;
        d.ModifieLe = maintenant;
        // Fiche d'attribution à signer : envoyée automatiquement 2 jours ouvrés plus tard (s'il y a du matériel attribué)
        if (d.FicheAttributionEnvoyeeLe is null && d.Materiels.Count > 0)
        {
            d.FicheAttributionPrevueLe = JoursOuvres.Ajouter(DateOnly.FromDateTime(DateTime.Today), 2);
            d.FicheAttributionAlerteLe = null;
        }
        db.Journal.Add(new Journal { Date = maintenant, Utilisateur = u.Signature, Action = "Demande envoyée", Details = $"n° {d.Numero} : demandeur prévenu, demande réalisée" });
        await ServiceTickets.NoterSurTicketsDeLaDemandeAsync(db, d.Id, u, maintenant,
            $"Nouveau matériel envoyé au demandeur (demande n° {d.Numero}) : l'ancien est à récupérer.", fermer: false, ct);
        await db.SaveChangesAsync(ct);

        string? avertissement = null;
        try { await notifications.MaterielEnvoyeAsync(d, DateOnly.FromDateTime(DateTime.Today), ct); }
        catch (Exception ex) { log.LogError(ex, "Courriel d'envoi du matériel"); avertissement = ex.Message; }
        return new ResultatDemande(d, avertissement);
    }

    public IReadOnlyList<string> Intervenants => options.Intervenants;

    /// <summary>Qui, au service informatique, traite la demande (un des intervenants de la configuration, ou personne).</summary>
    public async Task DefinirIntervenantAsync(int id, string? nom, Utilisateur u, CancellationToken ct = default)
    {
        if (!u.EstGestionnaire) throw new ErreurMetier("Réservé au service informatique.");
        var choix = Vide(nom);
        if (choix is not null && !options.Intervenants.Contains(choix)) throw new ErreurMetier($"« {choix} » ne fait pas partie du service informatique.");
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var d = await db.Demandes.FirstAsync(x => x.Id == id, ct);
        if (d.TraitePar == choix) return;
        var maintenant = DateTime.UtcNow;
        db.Journal.Add(new Journal { Date = maintenant, Utilisateur = u.Signature, Action = "Demande prise en charge",
            Details = $"n° {d.Numero} : {d.TraitePar ?? "personne"} → {choix ?? "personne"}" });
        d.TraitePar = choix;
        d.ModifieLe = maintenant;
        await db.SaveChangesAsync(ct);
    }

    /// <summary>
    /// Annule la réalisation (ou l'annulation) d'une demande terminée par erreur : elle repasse « En cours ».
    /// L'envoi noté et la fiche d'attribution programmée (pas encore partie) sont effacés, pour pouvoir refaire « Envoyer ».
    /// Les mails déjà envoyés ne sont pas rappelés ; le matériel et ses mouvements ne changent pas.
    /// </summary>
    public async Task<ResultatDemande> AnnulerRealisationAsync(int id, string? motif, Utilisateur u, CancellationToken ct = default)
    {
        if (!u.EstGestionnaire) throw new ErreurMetier("Réservé au service informatique.");
        if (motif?.Trim().Length > 500) throw new ErreurMetier("Motif trop long (500 caractères maximum).");
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var d = await db.Demandes.FirstAsync(x => x.Id == id, ct);
        if (d.StatutRealisation is not (StatutRealisation.Realisee or StatutRealisation.Annulee))
            throw new ErreurMetier("Cette demande n'est ni réalisée ni annulée.");
        var maintenant = DateTime.UtcNow;
        var avant = d.StatutRealisation;
        d.StatutRealisation = StatutRealisation.EnCours;
        d.RealiseeLe = null;
        d.EnvoiNotifieLe = null;
        if (d.FicheAttributionEnvoyeeLe is null) (d.FicheAttributionPrevueLe, d.FicheAttributionAlerteLe) = (null, null);
        d.ModifieLe = maintenant;
        var texte = $"{avant.Libelle()} annulée{(Vide(motif) is { } m ? $" : {m}" : "")} : la demande repasse « En cours »";
        db.Journal.Add(new Journal { Date = maintenant, Utilisateur = u.Signature, Action = "Réalisation annulée", Details = $"n° {d.Numero} : {texte}" });
        await ServiceTickets.NoterSurTicketsDeLaDemandeAsync(db, d.Id, u, maintenant, $"Demande n° {d.Numero} : {texte}.", fermer: false, ct);
        await db.SaveChangesAsync(ct);
        return new ResultatDemande(d, null);
    }

    /// <summary>
    /// Reprise des demandes restées « En cours d'envoi » (ancien fonctionnement, avant que « Envoyer » ne termine la demande) :
    /// passées « Réalisée » à la date de l'envoi. Renvoie le nombre de demandes reprises.
    /// </summary>
    public async Task<int> TerminerDemandesEnvoyeesAsync(CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var demandes = await db.Demandes.Where(d => d.StatutRealisation == StatutRealisation.EnCoursEnvoi && d.EnvoiNotifieLe != null).ToListAsync(ct);
        if (demandes.Count == 0) return 0;
        foreach (var d in demandes)
        {
            d.StatutRealisation = StatutRealisation.Realisee;
            d.RealiseeLe ??= d.EnvoiNotifieLe;
            d.ModifieLe = DateTime.UtcNow;
        }
        db.Journal.Add(new Journal { Date = DateTime.UtcNow, Utilisateur = "Application", Action = "Demandes envoyées terminées",
            Details = $"{string.Join(", ", demandes.OrderBy(d => d.Numero).Select(d => $"n° {d.Numero}"))} : « En cours d'envoi » → « Réalisée »" });
        await db.SaveChangesAsync(ct);
        return demandes.Count;
    }

    /// <summary>
    /// Détenteur proposé pour attribuer le matériel d'une demande : le site trouvé dans l'adresse de livraison (s'il n'y en a qu'un),
    /// sinon le demandeur (s'il est déjà connu de l'inventaire).
    /// </summary>
    public static async Task<(Site? Site, Personne? Personne)> DestinationParDefautAsync(ParcDbContext db, Demande d, CancellationToken ct = default)
    {
        var sites = ServiceTickets.SitesDeLAdresse(d.AdresseLivraison,
            await db.Sites.AsNoTracking().Where(s => s.Actif).Select(s => new ServiceTickets.SiteConnu(s.Id, s.Code, s.Nom)).ToListAsync(ct));
        if (sites.Count == 1) return (await db.Sites.AsNoTracking().FirstAsync(s => s.Id == sites[0].Id, ct), null);
        var email = d.DemandeurEmail.ToLower();
        return (null, await db.Personnes.AsNoTracking().FirstOrDefaultAsync(p => p.Actif && p.Email != null && p.Email.ToLower() == email, ct));
    }

    /// <summary>Envoie les fiches d'attribution prévues ce jour (ou avant, en cas de retard). Renvoie le nombre de demandes traitées.</summary>
    public async Task<int> EnvoyerFichesAttributionAsync(DateOnly aujourdhui, CancellationToken ct = default)
    {
        List<int> ids;
        await using (var db = await dbFactory.CreateDbContextAsync(ct))
            ids = await db.Demandes
                .Where(d => d.FicheAttributionPrevueLe != null && d.FicheAttributionPrevueLe <= aujourdhui && d.FicheAttributionEnvoyeeLe == null
                    && d.StatutValidation == StatutValidation.Validee && d.StatutRealisation != StatutRealisation.Annulee)
                .OrderBy(d => d.Numero).Select(d => d.Id).ToListAsync(ct);
        var envoyees = 0;
        foreach (var id in ids)
            if ((await EnvoyerFicheAttributionAsync(id, "Envoi automatique", alerter: true, ct)).Envoyee) envoyees++;
        return envoyees;
    }

    /// <summary>Bouton « Envoyer la fiche maintenant » sur la demande.</summary>
    public async Task<ResultatDemande> EnvoyerFicheAttributionMaintenantAsync(int id, Utilisateur u, CancellationToken ct = default)
    {
        if (!u.EstGestionnaire) throw new ErreurMetier("Réservé au service informatique.");
        var (d, envoyee, avertissement) = await EnvoyerFicheAttributionAsync(id, u.Signature, alerter: false, ct);
        if (!envoyee && avertissement is null)
            throw new ErreurMetier(d.Materiels.Count == 0
                ? "Aucun matériel n'est rattaché à la demande : indiquez d'abord le matériel attribué."
                : "Aucune fiche d'attribution pour le matériel rattaché : faites d'abord le mouvement « Sortie (attribution) ».");
        return new ResultatDemande(d, avertissement);
    }

    /// <summary>
    /// Fiche(s) d'attribution du matériel rattaché à la demande (la plus récente par matériel), avec les mentions à jour, en pièce jointe
    /// au détenteur à qui le matériel est attribué (site ou personne : destinataire de la fiche ; à défaut le demandeur).
    /// Sans fiche : le service informatique est prévenu une fois (envoi automatique).
    /// </summary>
    private async Task<(Demande Demande, bool Envoyee, string? Avertissement)> EnvoyerFicheAttributionAsync(int id, string auteur, bool alerter, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var d = await db.Demandes.Include(x => x.Materiels).FirstAsync(x => x.Id == id, ct);
        var materielIds = d.Materiels.Select(m => m.MaterielId).ToList();
        var ficheIds = (await db.Mouvements
                .Where(m => m.Type == TypeMouvement.Attribution && m.FicheId != null && materielIds.Contains(m.MaterielId))
                .Select(m => new { m.MaterielId, m.Numero, m.FicheId }).ToListAsync(ct))
            .GroupBy(m => m.MaterielId).Select(g => g.OrderByDescending(x => x.Numero).First().FicheId!.Value).Distinct().ToList();
        var maintenant = DateTime.UtcNow;

        if (ficheIds.Count == 0)
        {
            if (alerter && d.FicheAttributionAlerteLe is null)
            {
                try { await notifications.FicheAttributionManquanteAsync(d, options.Destinataires, ct); }
                catch (InvalidOperationException ex) { log.LogWarning(ex, "Alerte fiche d'attribution manquante (demande {Numero})", d.Numero); }
                d.FicheAttributionAlerteLe = maintenant;
                await db.SaveChangesAsync(ct);
            }
            return (d, false, null);
        }

        var fiches = await ServiceMouvements.ChargerFiche(db).Where(f => ficheIds.Contains(f.Id)).OrderBy(f => f.Numero).ToListAsync(ct);
        // PDF régénéré : mentions « fiche signée à renvoyer » à jour, y compris sur les fiches plus anciennes
        if (generateur is not null)
            foreach (var f in fiches)
            {
                try { f.Pdf = generateur.Generer(f, ancienMaterielARenvoyer: d.EstRemplacement); f.PdfGenereLe = maintenant; }
                catch (Exception ex) { log.LogError(ex, "PDF de la fiche {Code}", f.Code); }
            }
        var erreurs = new List<string>();
        var envois = new List<string>();
        foreach (var g in fiches.GroupBy(f => (string.IsNullOrWhiteSpace(f.DestinataireEmail) ? d.DemandeurEmail : f.DestinataireEmail).Trim().ToLowerInvariant()))
        {
            try
            {
                await notifications.FicheAttributionAsync(d, g.ToList(), g.Key, g.First().DestinataireNom ?? (g.Key == d.DemandeurEmail.ToLowerInvariant() ? d.DemandeurNom : null), ct);
                envois.Add($"{string.Join(", ", g.Select(f => f.Code))} à {g.Key}");
            }
            catch (InvalidOperationException ex) { erreurs.Add(ex.Message); }
        }
        // Échec d'envoi (tracé dans les courriels) : nouvel essai au prochain passage
        var avertissement = erreurs.Count > 0 ? string.Join(" ", erreurs) : null;
        if (avertissement is null) d.FicheAttributionEnvoyeeLe = maintenant;
        if (envois.Count > 0)
            db.Journal.Add(new Journal { Date = maintenant, Utilisateur = auteur, Action = "Fiche d'attribution envoyée", Details = $"n° {d.Numero} : {string.Join(" ; ", envois)}" });
        await db.SaveChangesAsync(ct);
        return (d, d.FicheAttributionEnvoyeeLe is not null, avertissement);
    }

    /// <summary>
    /// Relance les valideurs pour les demandes ni validées ni refusées depuis <see cref="OptionsDemandes.DelaiRelanceJours"/> jours
    /// (un seul mail récapitulatif ; chaque demande est relancée à nouveau après le même délai). Renvoie le nombre de demandes relancées.
    /// </summary>
    public async Task<int> RelancerAsync(DateTime maintenant, CancellationToken ct = default)
    {
        var limite = maintenant.AddDays(-options.DelaiRelanceJours);
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var demandes = await db.Demandes
            .Where(d => d.StatutValidation == StatutValidation.EnAttente && d.CreeLe <= limite && (d.DerniereRelanceLe == null || d.DerniereRelanceLe <= limite))
            .OrderBy(d => d.Numero).ToListAsync(ct);
        if (demandes.Count == 0) return 0;

        var valideurs = await ValideursAsync(db, ct);
        await notifications.RelanceDemandesAsync(demandes, valideurs.Count > 0 ? valideurs : options.Destinataires, maintenant, ct);
        foreach (var d in demandes) d.DerniereRelanceLe = maintenant;
        db.Journal.Add(new Journal
        {
            Date = maintenant, Utilisateur = "Relance automatique", Action = "Relance des demandes en attente",
            Details = string.Join(", ", demandes.Select(d => $"n° {d.Numero}")),
        });
        await db.SaveChangesAsync(ct);
        return demandes.Count;
    }

    /// <summary>
    /// Bouton « Terminer » d'une demande sans matériel de l'inventaire (« Autre », adresse email…) : passée « Réalisée »,
    /// le demandeur reçoit le mail habituel (avec le commentaire du service informatique).
    /// </summary>
    public async Task<ResultatDemande> TerminerSansMaterielAsync(int id, Utilisateur u, string? commentaire = null, CancellationToken ct = default)
    {
        Priorite priorite;
        await using (var db = await dbFactory.CreateDbContextAsync(ct))
        {
            var d = await db.Demandes.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, ct) ?? throw new ErreurMetier("Demande introuvable.");
            priorite = d.Priorite;
            commentaire ??= d.CommentaireInformatique;
        }
        return await MettreAJourTraitementAsync(id, priorite, StatutRealisation.Realisee, commentaire, u, ct);
    }

    /// <summary>Suivi du traitement par le service informatique (priorité, avancement, commentaire).</summary>
    /// <param name="materiels">N° internes du matériel attribué (null : inchangé). Obligatoires pour terminer une demande de matériel.</param>
    public async Task<ResultatDemande> MettreAJourTraitementAsync(int id, Priorite priorite, StatutRealisation statut, string? commentaire,
        Utilisateur u, CancellationToken ct = default, IReadOnlyCollection<string>? materiels = null)
    {
        if (!u.EstGestionnaire) throw new ErreurMetier("Réservé au service informatique.");
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var d = await db.Demandes.Include(x => x.Materiels).ThenInclude(x => x.Materiel).FirstAsync(x => x.Id == id, ct);
        if (d.StatutValidation != StatutValidation.Validee) throw new ErreurMetier("Seule une demande validée peut être traitée.");

        // Matériel attribué : rattaché à la demande (et visible sur sa fiche matériel)
        var maintenant = DateTime.UtcNow;
        if (materiels is not null)
        {
            var numeros = materiels.Select(n => n.Trim().ToUpperInvariant()).Where(n => n.Length > 0).Distinct().ToList();
            // N° interne, ou à défaut n° de série
            var candidats = await db.Materiels.Where(m => numeros.Contains(m.NumInterne.ToUpper()) || (m.NumSerie != null && numeros.Contains(m.NumSerie.ToUpper()))).ToListAsync(ct);
            var trouves = new List<Materiel>();
            var inconnus = new List<string>();
            foreach (var n in numeros)
            {
                var parNumero = candidats.Where(m => m.NumInterne.Equals(n, StringComparison.OrdinalIgnoreCase)).ToList();
                var retenus = parNumero.Count > 0 ? parNumero : candidats.Where(m => string.Equals(m.NumSerie?.Trim(), n, StringComparison.OrdinalIgnoreCase)).ToList();
                if (retenus.Count == 0) inconnus.Add(n);
                else if (retenus.Count > 1) throw new ErreurMetier($"N° de série {n} porté par plusieurs matériels ({string.Join(", ", retenus.Select(m => m.NumInterne))}) : choisissez le n° interne.");
                else if (!trouves.Contains(retenus[0])) trouves.Add(retenus[0]);
            }
            if (inconnus.Count > 0) throw new ErreurMetier($"Introuvable dans l'inventaire : {string.Join(", ", inconnus)}.");
            foreach (var lien in d.Materiels.Where(l => trouves.All(m => m.Id != l.MaterielId)).ToList())
            {
                d.Materiels.Remove(lien);
                db.Journal.Add(new Journal { Date = maintenant, Utilisateur = u.Signature, Action = JournalInventaire.RattacheDemande, MaterielId = lien.MaterielId,
                    Details = $"{lien.Materiel.NumInterne} détaché de la demande n° {d.Numero}" });
            }
            foreach (var m in trouves.Where(m => d.Materiels.All(l => l.MaterielId != m.Id)))
            {
                d.Materiels.Add(new DemandeMateriel { MaterielId = m.Id, Le = maintenant, Par = u.Signature });
                db.Journal.Add(new Journal { Date = maintenant, Utilisateur = u.Signature, Action = JournalInventaire.RattacheDemande, MaterielId = m.Id,
                    Details = $"{m.NumInterne} attribué pour la demande n° {d.Numero} ({d.DemandeurNom} – {d.Objets})" });
            }
        }
        if (statut == StatutRealisation.Realisee && d.Materiels.Count == 0 && ServiceTickets.TypesDemandes(d).Count > 0)
            throw new ErreurMetier("Pour terminer la demande, indiquez le n° interne du matériel attribué.");

        var devientRealisee = statut == StatutRealisation.Realisee && d.StatutRealisation != StatutRealisation.Realisee;
        d.Priorite = priorite;
        d.StatutRealisation = statut;
        d.CommentaireInformatique = Vide(commentaire);
        d.RealiseeLe = statut is StatutRealisation.Realisee or StatutRealisation.Annulee ? d.RealiseeLe ?? DateTime.UtcNow : null;
        d.ModifieLe = DateTime.UtcNow;
        db.Journal.Add(new Journal { Date = DateTime.UtcNow, Utilisateur = u.Signature, Action = "Demande mise à jour", Details = $"n° {d.Numero} : {statut.Libelle()}" });
        await db.SaveChangesAsync(ct);

        string? avertissement = null;
        // Pas de mail « réalisée » si le demandeur a déjà été prévenu de l'envoi du matériel
        if (devientRealisee && d.EnvoiNotifieLe is null)
        {
            try { await notifications.DemandeRealiseeAsync(d, ct); }
            catch (Exception ex) { avertissement = ex.Message; }
        }
        return new ResultatDemande(d, avertissement);
    }

    /// <summary>
    /// Crée après coup les tickets de rapatriement d'une demande de matériel qui n'en a pas
    /// (demande reçue avant la création automatique, ou remplacement non coché). Renvoie le nombre de tickets créés.
    /// </summary>
    public async Task<int> CreerTicketsRapatriementAsync(int demandeId, Utilisateur u, CancellationToken ct = default)
    {
        if (!u.EstGestionnaire) throw new ErreurMetier("Réservé au service informatique.");
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var d = await db.Demandes.FirstOrDefaultAsync(x => x.Id == demandeId, ct) ?? throw new ErreurMetier("Demande introuvable.");
        if (d.StatutValidation == StatutValidation.Refusee) throw new ErreurMetier("Demande refusée : pas de matériel à rapatrier.");
        if (await db.Tickets.AnyAsync(t => t.DemandeId == d.Id, ct)) throw new ErreurMetier("Cette demande a déjà son ticket de rapatriement.");
        // Adresses du demandeur : compte qui a saisi la demande et mail du demandeur
        var anciens = await ServiceTickets.AnciensMaterielsAsync(db, d, new[] { d.SaisiePar, d.DemandeurEmail }.Where(a => a.Length > 0).Distinct().ToList(), ct);
        if (anciens.Count == 0) throw new ErreurMetier("Cette demande ne porte pas sur du matériel (PC, écran, imprimante).");
        NoterAnciens(d, anciens);
        foreach (var ancien in anciens)
        {
            var t = await ServiceTickets.CreerTicketRapatriementAsync(db, d, ancien, ct);
            t.Messages.Add(new TicketMessage { Date = DateTime.UtcNow, Auteur = u.Nom, AuteurEmail = u.Email, Texte = $"Ticket créé après coup par {u.Nom}", Systeme = true });
        }
        await db.SaveChangesAsync(ct);
        return anciens.Count;
    }

    private static void NoterAnciens(Demande d, List<AncienMateriel> anciens)
    {
        var retenus = anciens.Select(a => a.Materiel).OfType<Materiel>().ToList();
        d.MaterielRemplace = retenus.Count == 0 ? null
            : Tronquer(string.Join(" ; ", retenus.Select(m => $"{m.NumInterne} – {m.Type.Libelle()} {m.Modele}".Trim())), 200);
        d.MaterielRemplaceId = retenus.FirstOrDefault()?.Id;
    }

    /// <summary>Valideurs de la page « Droits » (à défaut, ceux de la configuration).</summary>
    public async Task<List<string>> ValideursAsync(CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        return await ValideursAsync(db, ct);
    }

    private async Task<List<string>> ValideursAsync(ParcDbContext db, CancellationToken ct)
    {
        var valideurs = await ServiceDroits.ValideursAsync(db, ct);
        return valideurs.Count > 0 ? valideurs : [.. options.Valideurs];
    }

    private static string? Vide(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    private static string Tronquer(string s, int max) => s.Length <= max ? s : s[..(max - 1)] + "…";
}

/// <summary>Relance des demandes en attente de validation, chaque jour ouvré vers 8 h 30 (heure de Paris).</summary>
public sealed class RelanceDemandes(IServiceScopeFactory scopes, ILogger<RelanceDemandes> log) : BackgroundService
{
    private static readonly TimeZoneInfo Paris = TimeZoneInfo.FindSystemTimeZoneById("Europe/Paris");

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            var maintenant = TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, Paris);
            var prochaine = new DateTimeOffset(maintenant.Date.AddHours(8.5), maintenant.Offset);
            if (prochaine <= maintenant) prochaine = prochaine.AddDays(1);
            while (!JoursOuvres.EstOuvre(DateOnly.FromDateTime(prochaine.Date))) prochaine = prochaine.AddDays(1);
            try { await Task.Delay(prochaine - maintenant, ct); }
            catch (OperationCanceledException) { return; }

            try
            {
                using var scope = scopes.CreateScope();
                var service = scope.ServiceProvider.GetRequiredService<ServiceDemandes>();
                var n = await service.RelancerAsync(DateTime.UtcNow, ct);
                if (n > 0) log.LogInformation("{Nombre} demande(s) en attente relancée(s)", n);
                var fiches = await service.EnvoyerFichesAttributionAsync(DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, Paris).Date), ct);
                if (fiches > 0) log.LogInformation("{Nombre} fiche(s) d'attribution envoyée(s)", fiches);
                var rapport = await scope.ServiceProvider.GetRequiredService<ServiceActivite>()
                    .EnvoyerRapportDuMoisEcouleAsync(DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, Paris).Date), ct);
                if (rapport > 0) log.LogInformation("Rapport d'activité mensuel envoyé à {Nombre} destinataire(s)", rapport);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log.LogError(ex, "Relance des demandes en attente impossible");
            }
        }
    }
}

/// <summary>Jours ouvrés : du lundi au vendredi, hors jours fériés en France métropolitaine.</summary>
public static class JoursOuvres
{
    public static bool EstOuvre(DateOnly j) => j.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday) && !Feries(j.Year).Contains(j);

    /// <summary>Date après <paramref name="n"/> jours ouvrés (ex. envoi le vendredi + 2 jours ouvrés = mardi).</summary>
    public static DateOnly Ajouter(DateOnly depart, int n)
    {
        var j = depart;
        while (n > 0) { j = j.AddDays(1); if (EstOuvre(j)) n--; }
        return j;
    }

    private static HashSet<DateOnly> Feries(int annee)
    {
        // Dimanche de Pâques (algorithme de Meeus)
        int a = annee % 19, b = annee / 100, c = annee % 100, d = b / 4, e = b % 4, f = (b + 8) / 25, g = (b - f + 1) / 3,
            h = (19 * a + b - d - g + 15) % 30, i = c / 4, k = c % 4, l = (32 + 2 * e + 2 * i - h - k) % 7, m = (a + 11 * h + 22 * l) / 451;
        var paques = new DateOnly(annee, (h + l - 7 * m + 114) / 31, (h + l - 7 * m + 114) % 31 + 1);
        return
        [
            new(annee, 1, 1), paques.AddDays(1), new(annee, 5, 1), new(annee, 5, 8), paques.AddDays(39), paques.AddDays(50),
            new(annee, 7, 14), new(annee, 8, 15), new(annee, 11, 1), new(annee, 11, 11), new(annee, 12, 25),
        ];
    }
}
