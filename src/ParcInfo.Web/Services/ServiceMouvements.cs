using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using ParcInfo.Web.Data;
using ParcInfo.Web.Domain;

namespace ParcInfo.Web.Services;

public sealed class DemandeMouvement
{
    public TypeMouvement Type { get; set; } = TypeMouvement.Attribution;
    public List<int> MaterielIds { get; set; } = [];
    public DateOnly Date { get; set; } = DateOnly.FromDateTime(DateTime.Today);
    public string? Expediteur { get; set; }
    public int? DestinationSiteId { get; set; }
    public int? DestinationPersonneId { get; set; }
    public string? DestinationLibre { get; set; }
    public string? DocumentReference { get; set; }
    public string? Commentaire { get; set; }
    /// <summary>Attribution : adresse mail du destinataire (obligatoire), enregistrée sur la personne ou le site.</summary>
    public string? EmailDetenteur { get; set; }
    /// <summary>Correction du détenteur d'un matériel déjà attribué (erreur de saisie ou d'import) : mouvement tracé, sans fiche.</summary>
    public bool Correction { get; set; }
    /// <summary>
    /// Entrée dans le SI : le profil Microsoft du PC (compte de l'ancien utilisateur) est effacé ;
    /// le nom de l'ancien détenteur reste dans l'historique (expéditeur du mouvement).
    /// </summary>
    public bool EffacerProfilMicrosoft { get; set; } = true;
}

public sealed class NouveauMateriel
{
    public TypeMateriel Type { get; set; } = TypeMateriel.PcPortable;
    public string? NumInterne { get; set; }
    public string? Modele { get; set; }
    public string? NumSerie { get; set; }
    public string? Configuration { get; set; }
    public string? NumFacture { get; set; }
    /// <summary>PC Enrôlé ou PC Site, choisi pour chaque PC (obligatoire pour un PC).</summary>
    public CategoriePc? CategoriePc { get; set; }

    public bool EstUnPc => Type is TypeMateriel.PcFixe or TypeMateriel.PcPortable;
}

public sealed class DemandeAchat
{
    public List<NouveauMateriel> Materiels { get; set; } = [new()];
    public DateOnly Date { get; set; } = DateOnly.FromDateTime(DateTime.Today);
    public string? Fournisseur { get; set; }
    public string? DocumentReference { get; set; }
    public string? Commentaire { get; set; }
}

public sealed class ErreurMetier(string message) : Exception(message);

/// <summary>Matériel arrivé hors achat et jamais inventorié (retour, matériel retrouvé…) : entre directement en stock.</summary>
public sealed class MaterielNonInventorie
{
    public TypeMateriel Type { get; set; } = TypeMateriel.PcPortable;
    /// <summary>Nom du PC (obligatoire pour les PC) ; vide pour un écran ou une imprimante = numéro suivant de la nomenclature.</summary>
    public string? NumInterne { get; set; }
    public string? Modele { get; set; }
    public string? NumSerie { get; set; }
    public CategoriePc? CategoriePc { get; set; }
    /// <summary>D'où vient le matériel (rendu par…, retrouvé sur le site…).</summary>
    public string? Provenance { get; set; }
    public DateOnly Date { get; set; } = DateOnly.FromDateTime(DateTime.Today);
    public string? Commentaire { get; set; }
}

public sealed record ResultatMouvement(List<int> Numeros, Fiche? Fiche, string? Avertissement);

public sealed class ServiceMouvements(
    IDbContextFactory<ParcDbContext> dbFactory, GenerateurFiche generateur, ILogger<ServiceMouvements> log, ServiceNotifications? notifications = null)
{
    /// <summary>Prochain numéro interne libre pour la nomenclature actuelle (PC, PO, E, I + 4 chiffres).</summary>
    public static string Prefixe(TypeMateriel type) => type switch
    {
        TypeMateriel.PcFixe => "PC",
        TypeMateriel.PcPortable => "PO",
        TypeMateriel.Ecran => "E",
        TypeMateriel.Imprimante => "I",
        _ => throw new ArgumentOutOfRangeException(nameof(type)),
    };

    /// <summary>Modèles déjà présents dans le parc pour ce type de matériel, du plus courant au plus rare (suggestions de saisie).</summary>
    public async Task<List<string>> ModelesConnusAsync(TypeMateriel type, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var modeles = await db.Materiels.Where(m => m.Type == type && m.Modele != null).Select(m => m.Modele!).ToListAsync(ct);
        return modeles.Select(m => m.Trim()).Where(m => m.Length > 0)
            .GroupBy(m => m, StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(g => g.Count()).ThenBy(g => g.Key, StringComparer.CurrentCultureIgnoreCase)
            // Orthographe la plus fréquente parmi les variantes de casse
            .Select(g => g.GroupBy(x => x).OrderByDescending(x => x.Count()).First().Key)
            .ToList();
    }

    /// <summary>Modèles contenant tous les mots saisis (« v15 g4 » trouve « LENOVO - V15 G4 AMN »).</summary>
    public static IEnumerable<string> FiltrerModeles(IEnumerable<string> modeles, string? texte)
    {
        var mots = (texte ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return modeles.Where(m => mots.All(x => m.Contains(x, StringComparison.CurrentCultureIgnoreCase)));
    }

    public async Task<string> ProchainNumInterneAsync(TypeMateriel type, IEnumerable<string>? dejaReserves = null)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        var prefixe = Prefixe(type);
        var existants = await db.Materiels.Where(m => m.NumInterne.StartsWith(prefixe)).Select(m => m.NumInterne).ToListAsync();
        return ProchainNumero(prefixe, existants.Concat(dejaReserves ?? []));
    }

    public static string ProchainNumero(string prefixe, IEnumerable<string> existants)
    {
        var max = existants
            .Where(n => n.Length > prefixe.Length && n.StartsWith(prefixe, StringComparison.OrdinalIgnoreCase))
            .Select(n => int.TryParse(n[prefixe.Length..], out var i) ? i : 0)
            .DefaultIfEmpty(0).Max();
        return $"{prefixe}{max + 1:D4}";
    }

    /// <summary>Réception d'un achat : crée les matériels (en stock) et la fiche d'achat FIS.</summary>
    public async Task<ResultatMouvement> ReceptionnerAchatAsync(DemandeAchat demande, Utilisateur auteur, CancellationToken ct = default)
    {
        if (demande.Materiels.Count == 0) throw new ErreurMetier("Ajoutez au moins un matériel.");
        // Champs obligatoires : fournisseur ; pour chaque ligne n° de facture et n° de série, et nom (n° interne) des PC
        var manquants = new List<string>();
        if (string.IsNullOrWhiteSpace(demande.Fournisseur)) manquants.Add("le fournisseur");
        void Lignes(string libelle, Func<NouveauMateriel, bool> manque)
        {
            var lignes = demande.Materiels.Select((n, i) => (n, i)).Where(x => manque(x.n)).Select(x => x.i + 1).ToList();
            if (lignes.Count > 0) manquants.Add($"{libelle} (ligne {string.Join(", ", lignes)})");
        }
        Lignes("le nom du PC", n => n.EstUnPc && string.IsNullOrWhiteSpace(n.NumInterne));
        Lignes("le n° de série", n => string.IsNullOrWhiteSpace(n.NumSerie));
        Lignes("le n° de facture", n => string.IsNullOrWhiteSpace(n.NumFacture));
        if (manquants.Count > 0) throw new ErreurMetier($"À renseigner : {string.Join(" ; ", manquants)}.");
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var maintenant = DateTime.UtcNow;
        var reserves = new List<string>();
        var crees = new List<Materiel>();
        foreach (var n in demande.Materiels)
        {
            var num = string.IsNullOrWhiteSpace(n.NumInterne)
                ? await ProchainNumInterneAsync(n.Type, reserves)
                : n.NumInterne.Trim().ToUpperInvariant();
            if (reserves.Contains(num) || await db.Materiels.AnyAsync(m => m.NumInterne == num, ct))
                throw new ErreurMetier($"Le numéro interne {num} existe déjà.");
            reserves.Add(num);
            var m = new Materiel
            {
                NumInterne = num, Type = n.Type, Modele = Vide(n.Modele), NumSerie = Vide(n.NumSerie),
                Configuration = Vide(n.Configuration), NumFacture = Vide(n.NumFacture), Statut = StatutMateriel.EnStock,
                CategoriePc = n.EstUnPc ? n.CategoriePc : null,
                AnneeAcquisition = demande.Date.Year, CreeLe = maintenant, ModifieLe = maintenant,
            };
            db.Materiels.Add(m);
            crees.Add(m);
        }
        await db.SaveChangesAsync(ct);

        var resultat = await CreerMouvementsAsync(new DemandeMouvement
        {
            Type = TypeMouvement.Achat, MaterielIds = crees.Select(m => m.Id).ToList(), Date = demande.Date,
            Expediteur = demande.Fournisseur, DocumentReference = demande.DocumentReference, Commentaire = demande.Commentaire,
        }, auteur, ct);

        var echec = await NotifierAsync(db, Notification.ReceptionAchat,
            $"Réception d'achat : {crees.Count} matériel{(crees.Count > 1 ? "s" : "")} – {demande.Fournisseur!.Trim()}",
            $"Du matériel acheté a été réceptionné le {demande.Date:dd/MM/yyyy} et entré en stock :",
            crees, demande.Fournisseur, demande.DocumentReference, resultat.Fiche, auteur, ct);
        return echec is null ? resultat
            : resultat with { Avertissement = string.Join(" ", new[] { resultat.Avertissement, echec }.Where(x => x is not null)) };
    }

    /// <summary>Mail aux abonnés de la notification ; renvoie l'avertissement à afficher si un envoi a échoué (l'opération reste faite).</summary>
    private async Task<string?> NotifierAsync(ParcDbContext db, Notification n, string sujet, string introduction, IReadOnlyList<Materiel> materiels,
        string? fournisseur, string? documentReference, Fiche? fiche, Utilisateur auteur, CancellationToken ct)
    {
        if (notifications is null) return null;
        try
        {
            var abonnes = await ServiceDroits.AbonnesAsync(db, n, ct);
            if (abonnes.Count == 0) return null;
            await notifications.MaterielRecuAsync(abonnes, sujet, introduction, materiels, fournisseur, documentReference, fiche, auteur.Nom, ct);
            return null;
        }
        catch (Exception ex) when (ex is InvalidOperationException or DbUpdateException)
        {
            log.LogWarning(ex, "Notification « {Notification} » non envoyée", n);
            return $"Notification « {n.Libelle()} » : {ex.Message}";
        }
    }

    /// <summary>
    /// Ajoute au parc un matériel qui n'avait pas été inventorié : il entre en stock avec un mouvement
    /// « Entrée initiale (inventaire) », sans fiche ni facture. Il peut ensuite être attribué par une sortie.
    /// </summary>
    public async Task<Materiel> AjouterMaterielNonInventorieAsync(MaterielNonInventorie d, Utilisateur auteur, CancellationToken ct = default)
    {
        if (!auteur.EstGestionnaire) throw new ErreurMetier("Réservé au service informatique.");
        var estPc = d.Type is TypeMateriel.PcFixe or TypeMateriel.PcPortable;
        var manquants = new List<string>();
        if (estPc && string.IsNullOrWhiteSpace(d.NumInterne)) manquants.Add("le nom du PC");
        if (string.IsNullOrWhiteSpace(d.NumSerie)) manquants.Add("le n° de série");
        if (manquants.Count > 0) throw new ErreurMetier($"À renseigner : {string.Join(" ; ", manquants)}.");

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var num = string.IsNullOrWhiteSpace(d.NumInterne) ? await ProchainNumInterneAsync(d.Type) : d.NumInterne.Trim().ToUpperInvariant();
        if (await db.Materiels.AnyAsync(m => m.NumInterne == num, ct)) throw new ErreurMetier($"Le numéro interne {num} existe déjà.");
        var maintenant = DateTime.UtcNow;
        var m = new Materiel
        {
            NumInterne = num, Type = d.Type, Modele = Vide(d.Modele), NumSerie = Vide(d.NumSerie), Statut = StatutMateriel.EnStock,
            CategoriePc = estPc ? d.CategoriePc : null, Commentaire = Vide(d.Commentaire), CreeLe = maintenant, ModifieLe = maintenant,
        };
        m.Mouvements.Add(new Mouvement
        {
            Numero = (await db.Mouvements.MaxAsync(x => (int?)x.Numero, ct) ?? 0) + 1,
            Type = TypeMouvement.EntreeInitiale, Date = d.Date, Expediteur = Vide(d.Provenance),
            DestinationLibre = RegleMouvement.ServiceInformatique, Commentaire = "Matériel non inventorié ajouté au parc",
            CreePar = auteur.Signature, CreeLe = maintenant,
        });
        db.Materiels.Add(m);
        db.Journal.Add(new Journal { Date = maintenant, Utilisateur = auteur.Signature, Action = "Nouveau matériel (non inventorié)",
            Details = $"{num} – {d.Type.Libelle()} {m.Modele} (n° série {m.NumSerie})" });
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateException) { throw new ErreurMetier("Un autre enregistrement vient d'avoir lieu en même temps : réessayez."); }
        await NotifierAsync(db, Notification.NouveauMateriel, $"Nouveau matériel au parc : {num} – {d.Type.Libelle()}",
            "Un matériel qui n'était pas inventorié a été ajouté au parc (en stock) :", [m], d.Provenance, null, null, auteur, ct);
        return m;
    }

    public const string MentionCorrection = "Correction du détenteur (sans fiche)";

    public async Task<ResultatMouvement> CreerMouvementsAsync(DemandeMouvement d, Utilisateur auteur, CancellationToken ct = default)
    {
        if (d.MaterielIds.Count == 0) throw new ErreurMetier("Sélectionnez au moins un matériel.");
        var regle = RegleMouvement.Pour(d.Type);

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var materiels = await db.Materiels
            .Include(m => m.Site).Include(m => m.Personne)
            .Where(m => d.MaterielIds.Contains(m.Id)).ToListAsync(ct);
        if (materiels.Count != d.MaterielIds.Distinct().Count()) throw new ErreurMetier("Un des matériels sélectionnés est introuvable.");

        var refuses = materiels.Where(m => !regle.EstAutorisePour(m.Statut)).ToList();
        if (refuses.Count > 0)
            throw new ErreurMetier($"« {d.Type.Libelle()} » impossible pour : " +
                string.Join(", ", refuses.Select(m => $"{m.NumInterne} ({m.Statut.Libelle()})")));

        if (d.Correction && (d.Type != TypeMouvement.Attribution || materiels.Any(m => m.Statut != StatutMateriel.Attribue)))
            throw new ErreurMetier("La correction sans fiche ne s'applique qu'au changement de détenteur d'un matériel déjà attribué.");

        var site = d.DestinationSiteId is { } sid ? await db.Sites.Include(s => s.Region).FirstAsync(s => s.Id == sid, ct) : null;
        var personne = d.DestinationPersonneId is { } pid ? await db.Personnes.Include(p => p.Region).FirstAsync(p => p.Id == pid, ct) : null;
        if (site != null && personne != null) throw new ErreurMetier("Choisissez un site OU une personne, pas les deux.");
        if (regle.DestinationEstDetenteur && site == null && personne == null)
            throw new ErreurMetier("Choisissez le site ou la personne destinataire.");

        // Adresse du destinataire d'une attribution, obligatoire : enregistrée sur la personne ou le site,
        // elle donne accès à « Mon matériel » et au téléchargement de la fiche.
        string? emailDestinataire = null;
        if (personne?.Partage == true && materiels.Any(m => m.Type != TypeMateriel.PcPortable))
            throw new ErreurMetier($"« {personne.NomComplet} » est un poste partagé : seuls des PC portables peuvent lui être attribués.");
        // Poste partagé (télétravail) : pas d'adresse mail
        if (regle.DestinationEstDetenteur && personne?.Partage != true)
        {
            emailDestinataire = (Vide(d.EmailDetenteur) ?? personne?.Email ?? site?.Email)?.ToLowerInvariant();
            if (emailDestinataire is null) throw new ErreurMetier("L'adresse mail du destinataire est obligatoire.");
            if (!FormulaireDemande.EmailValide(emailDestinataire)) throw new ErreurMetier($"Adresse mail invalide : {emailDestinataire}.");
            if (personne != null) personne.Email = emailDestinataire;
            if (site != null) site.Email = emailDestinataire;
        }

        var maintenant = DateTime.UtcNow;
        var prochain = (await db.Mouvements.MaxAsync(m => (int?)m.Numero, ct) ?? 0) + 1;
        var mouvements = new List<Mouvement>();
        var profilsEffaces = new List<string>();

        foreach (var m in materiels.OrderBy(m => m.NumInterne))
        {
            var mv = new Mouvement
            {
                Numero = prochain++,
                Materiel = m,
                Type = d.Type,
                Date = d.Date,
                Expediteur = Vide(d.Expediteur) ?? regle.ExpediteurParDefaut ?? (m.DetenteurLibelle is { Length: > 0 } det ? det : null),
                DestinationSite = site,
                DestinationPersonne = personne,
                DestinationLibre = site == null && personne == null ? Vide(d.DestinationLibre) ?? regle.DestinationParDefaut : null,
                Region = (site?.Region ?? personne?.Region)?.Nom ?? (await RegionDe(db, m, ct)),
                DocumentReference = Vide(d.DocumentReference),
                Commentaire = d.Correction ? string.Join(" — ", new[] { MentionCorrection, Vide(d.Commentaire) }.OfType<string>()) : Vide(d.Commentaire),
                CreePar = auteur.Signature,
                CreeLe = maintenant,
            };
            mouvements.Add(mv);
            db.Mouvements.Add(mv);

            m.Statut = regle.StatutResultant;
            if (d.Type == TypeMouvement.Restitution && d.EffacerProfilMicrosoft && !string.IsNullOrWhiteSpace(m.ProfilMicrosoft))
            {
                profilsEffaces.Add($"{m.NumInterne} ({m.ProfilMicrosoft})");
                mv.ProfilMicrosoftEfface = m.ProfilMicrosoft;
                m.ProfilMicrosoft = null;
            }
            if (regle.DestinationEstDetenteur)
            {
                m.SiteId = site?.Id;
                m.PersonneId = personne?.Id;
                // Catégorie du PC selon son détenteur : PC Site pour un site, PC Enrôlé pour une personne
                if (m.EstUnPc) m.CategoriePc = site is not null ? CategoriePc.Site : CategoriePc.Enrole;
                m.RegionId = site?.RegionId ?? personne?.RegionId ?? m.RegionId;
            }
            else
            {
                m.SiteId = null;
                m.PersonneId = null;
            }
            m.ModifieLe = maintenant;
        }

        Fiche? fiche = null;
        if (regle.Fiche is { } typeFiche && !d.Correction)
        {
            var numero = mouvements[0].Numero;
            fiche = new Fiche
            {
                Type = typeFiche,
                Annee = d.Date.Year,
                Numero = numero,
                Code = RegleMouvement.CodeFiche(typeFiche, d.Date.Year, numero),
                DestinataireNom = site?.Libelle ?? personne?.NomComplet ?? Vide(d.DestinationLibre) ?? regle.DestinationParDefaut,
                DestinataireEmail = d.Type == TypeMouvement.Attribution ? emailDestinataire : null,
                CreePar = auteur.Signature,
                CreeLe = maintenant,
                Mouvements = mouvements,
            };
            db.Fiches.Add(fiche);
        }

        await ServiceTickets.NoterMouvementsAsync(db, mouvements, auteur, maintenant, ct);
        db.Journal.Add(new Journal
        {
            Date = maintenant, Utilisateur = auteur.Signature, Action = d.Correction ? "Correction du détenteur" : d.Type.Libelle(),
            MaterielId = materiels.Count == 1 ? materiels[0].Id : null,
            Details = $"{((site?.Libelle ?? personne?.NomComplet ?? mouvements[0].DestinationLibre) is { } vers ? $"Vers {vers} – " : "")}Mouvements {mouvements[0].Numero}–{mouvements[^1].Numero} : {string.Join(", ", materiels.Select(m => m.NumInterne))}" +
                      (fiche is null ? "" : $" — fiche {fiche.Code}") +
                      (profilsEffaces.Count == 0 ? "" : $" — profil Microsoft effacé : {string.Join(", ", profilsEffaces)}"),
        });

        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException)
        {
            throw new ErreurMetier("Un autre mouvement vient d'être enregistré en même temps : réessayez.");
        }

        string? avertissement = null;
        if (fiche != null)
        {
            // Le mouvement est déjà enregistré : un problème de PDF ne doit pas le faire échouer.
            try
            {
                fiche.Pdf = generateur.Generer(fiche);
                fiche.PdfGenereLe = DateTime.UtcNow;
                await db.SaveChangesAsync(ct);
            }
            catch (Exception ex)
            {
                log.LogError(ex, "Génération du PDF {Code} impossible", fiche.Code);
                avertissement = $"Mouvement enregistré, mais le PDF de la fiche n'a pas pu être généré ({ex.Message}). Utilisez « Régénérer » dans Fiches.";
            }
        }
        return new ResultatMouvement(mouvements.Select(m => m.Numero).ToList(), fiche, avertissement);
    }

    private static async Task<string?> RegionDe(ParcDbContext db, Materiel m, CancellationToken ct) =>
        m.RegionId is { } id ? await db.Regions.Where(r => r.Id == id).Select(r => r.Nom).FirstOrDefaultAsync(ct) : null;

    /// <summary>
    /// Supprime définitivement un matériel et son historique de mouvements. Les fiches PDF déjà émises sont conservées,
    /// les tickets restent avec le n° interne saisi ; la suppression est tracée dans le journal.
    /// </summary>
    public async Task SupprimerMaterielAsync(int id, Utilisateur u, CancellationToken ct = default)
    {
        if (!u.EstGestionnaire) throw new ErreurMetier("Réservé au service informatique.");
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var m = await db.Materiels.Include(x => x.Mouvements).Include(x => x.Personne).Include(x => x.Site).Include(x => x.Demandes).FirstOrDefaultAsync(x => x.Id == id, ct)
            ?? throw new ErreurMetier("Matériel introuvable.");
        db.Materiels.Remove(m);
        db.Journal.Add(new Journal
        {
            Date = DateTime.UtcNow, Utilisateur = u.Signature, Action = JournalInventaire.MaterielSupprime, MaterielId = m.Id,
            Instantane = InstantaneMateriel.Depuis(m, m.Personne?.Email ?? m.Site?.Email, m.Mouvements, m.Demandes.Select(x => x.DemandeId)).Serialiser(),
            Details = $"{m.NumInterne} – {m.Type.Libelle()} {m.Modele} (n° série {m.NumSerie ?? "?"}, statut {m.Statut.Libelle()}, " +
                      $"{m.Mouvements.Count} mouvement(s) supprimé(s))",
        });
        await db.SaveChangesAsync(ct);
    }

    /// <summary>
    /// Restaure depuis le journal d'inventaire : annule une suppression (matériel et mouvements recréés), ou remet les valeurs
    /// d'avant une modification. La restauration est elle-même tracée, et une restauration de modification peut être annulée à son tour.
    /// </summary>
    public async Task<string> RestaurerAsync(int journalId, Utilisateur u, CancellationToken ct = default)
    {
        if (!u.EstGestionnaire) throw new ErreurMetier("Réservé au service informatique.");
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var j = await db.Journal.FirstOrDefaultAsync(x => x.Id == journalId, ct) ?? throw new ErreurMetier("Entrée du journal introuvable.");
        if (j.Instantane is null) throw new ErreurMetier("Cette entrée ne peut pas être restaurée.");
        if (j.RestaureLe is not null) throw new ErreurMetier($"Déjà restauré par {j.RestaurePar}.");
        // État d'un matériel (suppression, modification) ; une suppression de mouvement a son propre état (voir plus bas)
        var inst = j.Action == JournalInventaire.MouvementSupprime ? null : InstantaneMateriel.Lire(j.Instantane);
        var maintenant = DateTime.UtcNow;
        var trace = new Journal { Date = maintenant, Utilisateur = u.Signature, Action = JournalInventaire.MaterielRestaure };
        string message;

        if (j.Action == JournalInventaire.MaterielSupprime && inst is not null)
        {
            if (await db.Materiels.AnyAsync(m => m.NumInterne == inst.NumInterne, ct))
                throw new ErreurMetier($"Le n° interne {inst.NumInterne} est repris par un autre matériel : renommez-le d'abord.");
            // Même identifiant qu'avant la suppression (jamais réattribué) : l'historique du journal et les liens restent rattachés
            var ancienId = j.MaterielId is { } a && !await db.Materiels.AnyAsync(x => x.Id == a, ct) ? a : 0;
            var m = new Materiel { Id = ancienId, Statut = inst.Statut, CreeLe = inst.CreeLe, ModifieLe = maintenant };
            inst.AppliquerChampsA(m);
            // Détenteur, région ou fiche supprimés depuis : laissés vides
            m.SiteId = inst.SiteId is { } sid && await db.Sites.AnyAsync(x => x.Id == sid, ct) ? sid : null;
            m.PersonneId = inst.PersonneId is { } pid && await db.Personnes.AnyAsync(x => x.Id == pid, ct) ? pid : null;
            if (m.RegionId is { } rid && !await db.Regions.AnyAsync(x => x.Id == rid, ct)) m.RegionId = null;
            var sites = await db.Sites.Select(x => x.Id).ToListAsync(ct);
            var personnes = await db.Personnes.Select(x => x.Id).ToListAsync(ct);
            var fiches = await db.Fiches.Select(x => x.Id).ToListAsync(ct);
            var numeros = (await db.Mouvements.Select(x => x.Numero).ToListAsync(ct)).ToHashSet();
            var prochain = numeros.DefaultIfEmpty(0).Max() + 1;
            foreach (var x in inst.Mouvements)
                m.Mouvements.Add(new Mouvement
                {
                    Numero = numeros.Contains(x.Numero) ? prochain++ : x.Numero, NumeroOrigine = x.NumeroOrigine, Type = x.Type, Date = x.Date,
                    Expediteur = x.Expediteur, DestinationLibre = x.DestinationLibre, Region = x.Region, DocumentReference = x.DocumentReference,
                    DestinationSiteId = x.DestinationSiteId is { } ds && sites.Contains(ds) ? ds : null,
                    DestinationPersonneId = x.DestinationPersonneId is { } dp && personnes.Contains(dp) ? dp : null,
                    FicheId = x.FicheId is { } f && fiches.Contains(f) ? f : null,
                    DateReception = x.DateReception, Commentaire = x.Commentaire, CreePar = x.CreePar, CreeLe = x.CreeLe,
                    ProfilMicrosoftEfface = x.ProfilMicrosoftEfface,
                });
            var demandes = await db.Demandes.Where(x => inst.Demandes.Contains(x.Id)).Select(x => x.Id).ToListAsync(ct);
            foreach (var dem in demandes) m.Demandes.Add(new DemandeMateriel { DemandeId = dem, Le = maintenant, Par = u.Signature });
            db.Materiels.Add(m);
            await db.SaveChangesAsync(ct);
            trace.MaterielId = m.Id;
            trace.Details = $"{m.NumInterne} : suppression annulée ({m.Mouvements.Count} mouvement(s) restauré(s))";
            message = $"{m.NumInterne} restauré avec ses {m.Mouvements.Count} mouvement(s).";
        }
        else if (j.Action == JournalInventaire.MouvementSupprime)
        {
            var s = InstantaneSuppressionMouvement.Lire(j.Instantane);
            var m = await db.Materiels.FirstOrDefaultAsync(x => x.Id == s.MaterielId, ct)
                ?? throw new ErreurMetier("Ce matériel a été supprimé depuis : restaurez d'abord sa suppression.");
            var x = s.Mouvement;
            Fiche? fiche = null;
            if (s.Fiche is { } f)
            {
                fiche = await db.Fiches.FirstOrDefaultAsync(y => y.IdPublic == f.IdPublic, ct);
                if (fiche is null)
                {
                    if (await db.Fiches.AnyAsync(y => y.Code == f.Code, ct)) throw new ErreurMetier($"Une autre fiche porte déjà le code {f.Code}.");
                    fiche = new Fiche
                    {
                        IdPublic = f.IdPublic, Type = f.Type, Annee = f.Annee, Numero = f.Numero, Code = f.Code, DestinataireNom = f.DestinataireNom,
                        DestinataireEmail = f.DestinataireEmail, Pdf = f.Pdf, PdfGenereLe = f.PdfGenereLe, CreePar = f.CreePar, CreeLe = f.CreeLe,
                    };
                    db.Fiches.Add(fiche);
                }
            }
            else if (x.FicheId is { } fid) fiche = await db.Fiches.FirstOrDefaultAsync(y => y.Id == fid, ct);
            var numero = await db.Mouvements.AnyAsync(y => y.Numero == x.Numero, ct)
                ? (await db.Mouvements.MaxAsync(y => (int?)y.Numero, ct) ?? 0) + 1 : x.Numero;
            var mv = new Mouvement
            {
                Numero = numero, NumeroOrigine = x.NumeroOrigine, Materiel = m, Type = x.Type, Date = x.Date, Expediteur = x.Expediteur,
                DestinationSiteId = x.DestinationSiteId is { } ds && await db.Sites.AnyAsync(y => y.Id == ds, ct) ? ds : null,
                DestinationPersonneId = x.DestinationPersonneId is { } dp && await db.Personnes.AnyAsync(y => y.Id == dp, ct) ? dp : null,
                DestinationLibre = x.DestinationLibre, Region = x.Region, DocumentReference = x.DocumentReference, DateReception = x.DateReception,
                Commentaire = x.Commentaire, Fiche = fiche, CreePar = x.CreePar, CreeLe = x.CreeLe, ProfilMicrosoftEfface = x.ProfilMicrosoftEfface,
            };
            db.Mouvements.Add(mv);
            // L'annulation de cette entrée avait remis le profil Microsoft : l'entrée restaurée l'efface de nouveau
            if (s.EtatMateriel is { } fiche0)
            {
                var (num, type) = (m.NumInterne, m.Type);
                fiche0.AppliquerChampsA(m);
                (m.NumInterne, m.Type) = (num, type);
            }
            else if (s.ProfilRemis is { } remis && m.ProfilMicrosoft == remis) m.ProfilMicrosoft = null;
            // La suppression avait remis le matériel dans l'état précédent : il retrouve l'état que ce mouvement lui donnait
            if (s.EtatModifie)
            {
                m.Statut = s.Statut;
                m.SiteId = s.SiteId is { } sid && await db.Sites.AnyAsync(y => y.Id == sid, ct) ? sid : null;
                m.PersonneId = s.PersonneId is { } pid && await db.Personnes.AnyAsync(y => y.Id == pid, ct) ? pid : null;
                m.ModifieLe = maintenant;
            }
            trace.Action = JournalInventaire.MouvementRestaure;
            trace.MaterielId = m.Id;
            trace.Details = $"Mouvement n° {numero} ({x.Type.Libelle()}) de {m.NumInterne} restauré{(fiche is null ? "" : $" avec la fiche {fiche.Code}")}"
                + (s.EtatModifie ? $" ; {m.NumInterne} repasse « {m.Statut.Libelle()} »" : "");
            message = $"Mouvement n° {numero} restauré.";
        }
        else if (j.Action is JournalInventaire.MaterielModifie or JournalInventaire.MaterielRestaure && inst is not null)
        {
            var m = await db.Materiels.Include(x => x.Personne).Include(x => x.Site).FirstOrDefaultAsync(x => x.Id == j.MaterielId, ct)
                ?? throw new ErreurMetier("Ce matériel a été supprimé depuis : restaurez d'abord sa suppression.");
            if (inst.NumInterne != m.NumInterne && await db.Materiels.AnyAsync(x => x.NumInterne == inst.NumInterne && x.Id != m.Id, ct))
                throw new ErreurMetier($"Le n° interne {inst.NumInterne} est repris par un autre matériel : renommez-le d'abord.");
            var regions = await db.Regions.ToDictionaryAsync(r => r.Id, r => r.Nom, ct);
            var emailActuel = m.Personne?.Email ?? m.Site?.Email;
            var avant = (Materiel)db.Entry(m).CurrentValues.ToObject();
            trace.Instantane = InstantaneMateriel.Depuis(m, emailActuel).Serialiser();
            inst.AppliquerChampsA(m);
            var changements = JournalInventaire.Differences(avant, m, id => id is { } r ? regions.GetValueOrDefault(r) : null);
            // Adresse du détenteur : seulement s'il s'agit toujours du même détenteur
            if (inst.EmailDetenteur is { } e && m.SiteId == inst.SiteId && m.PersonneId == inst.PersonneId
                && !string.Equals(e, emailActuel, StringComparison.OrdinalIgnoreCase))
            {
                if (m.Personne is not null) m.Personne.Email = e;
                else if (m.Site is not null) m.Site.Email = e;
                changements.Add($"Mail de {m.DetenteurLibelle} : {emailActuel ?? "—"} → {e}");
            }
            if (changements.Count == 0) throw new ErreurMetier("Le matériel a déjà ces valeurs : rien à restaurer.");
            m.ModifieLe = maintenant;
            trace.MaterielId = m.Id;
            trace.Details = JournalInventaire.Tronquer($"{m.NumInterne} : valeurs d'avant la modification de {j.Utilisateur.Split(" <")[0]} du {j.Date:dd/MM/yyyy} remises ; {string.Join(" ; ", changements)}");
            message = $"{m.NumInterne} : {changements.Count} valeur(s) restaurée(s).";
        }
        else throw new ErreurMetier("Cette entrée ne peut pas être restaurée.");

        j.RestaureLe = maintenant;
        j.RestaurePar = u.Signature;
        db.Journal.Add(trace);
        await db.SaveChangesAsync(ct);
        return message;
    }

    /// <summary>
    /// Supprime un mouvement (doublon, erreur de saisie). Si c'était le dernier mouvement du matériel, celui-ci reprend l'état
    /// (statut, détenteur) que lui donnait le mouvement précédent. Une fiche qui ne contenait que ce mouvement est supprimée avec lui.
    /// La suppression est notée dans le journal d'inventaire et peut être annulée (« Restaurer »).
    /// </summary>
    /// <summary>Ce que deviendra le matériel si l'on annule ce mouvement (pour la question posée avant l'annulation).</summary>
    public sealed record ApercuAnnulation(int Numero, string Libelle, bool EstDernier, string? AncienneAffectation);

    private static (DateOnly, int) OrdreMouvement(Mouvement x) => (x.Date ?? DateOnly.MinValue, x.Numero);

    /// <summary>Affectation donnée par un mouvement : détenteur pour une attribution, sinon statut (« En stock »…).</summary>
    private static string AffectationApres(Mouvement x)
    {
        var regle = RegleMouvement.Pour(x.Type);
        var detenteur = x.DestinationSite?.Libelle ?? x.DestinationPersonne?.NomComplet;
        return regle.DestinationEstDetenteur && detenteur is not null ? detenteur
            : regle.StatutResultant == StatutMateriel.EnStock ? "Service informatique (en stock)" : regle.StatutResultant.Libelle();
    }

    /// <summary>
    /// Entrées enregistrées avant la mémorisation du profil sur le mouvement : profil retrouvé dans le journal
    /// (« Mouvements 2120–2121 : … — profil Microsoft effacé : PC0001 (profil) »).
    /// </summary>
    private static async Task<string?> ProfilEffaceSelonJournalAsync(ParcDbContext db, Mouvement mv, string numInterne, CancellationToken ct)
    {
        var action = TypeMouvement.Restitution.Libelle();
        var lignes = await db.Journal.Where(j => j.Action == action && j.Details != null && j.Details.Contains("profil Microsoft effacé"))
            .Select(j => j.Details!).ToListAsync(ct);
        foreach (var l in lignes)
        {
            var plage = Regex.Match(l, @"Mouvements (\d+)–(\d+)");
            if (!plage.Success || mv.Numero < int.Parse(plage.Groups[1].Value) || mv.Numero > int.Parse(plage.Groups[2].Value)) continue;
            var effaces = l[(l.IndexOf("profil Microsoft effacé", StringComparison.Ordinal))..];
            var p = Regex.Match(effaces, $@"(?<![\w-]){Regex.Escape(numInterne)} \(([^()]+)\)");
            if (p.Success) return p.Groups[1].Value;
        }
        return null;
    }

    /// <summary>
    /// Fiche matériel telle qu'elle était juste après le mouvement (donc, hors statut, détenteur, région et profil, comme avant lui) :
    /// la première modification enregistrée depuis dans le journal garde l'état d'avant. Null si la fiche n'a pas été modifiée depuis.
    /// </summary>
    private static async Task<InstantaneMateriel?> FicheAvantModificationsAsync(ParcDbContext db, int materielId, DateTime depuis, CancellationToken ct)
    {
        string[] actions = [JournalInventaire.MaterielModifie, JournalInventaire.MaterielRestaure, "Catégorie PC"];
        var j = await db.Journal.Where(x => x.MaterielId == materielId && x.Date > depuis && actions.Contains(x.Action) && x.Instantane != null)
            .OrderBy(x => x.Date).ThenBy(x => x.Id).FirstOrDefaultAsync(ct);
        if (j is null) return null;
        try { return InstantaneMateriel.Lire(j.Instantane!); }
        catch (Exception) { return null; }
    }

    public async Task<ApercuAnnulation> ApercuAnnulationAsync(int mouvementId, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var mv = await db.Mouvements.Include(x => x.Materiel).FirstOrDefaultAsync(x => x.Id == mouvementId, ct)
            ?? throw new ErreurMetier("Mouvement introuvable.");
        var autres = await db.Mouvements.Include(x => x.DestinationSite).Include(x => x.DestinationPersonne)
            .Where(x => x.MaterielId == mv.MaterielId && x.Id != mv.Id).ToListAsync(ct);
        var dernier = autres.All(x => OrdreMouvement(x).CompareTo(OrdreMouvement(mv)) < 0);
        var precedent = dernier ? autres.MaxBy(OrdreMouvement) : null;
        return new ApercuAnnulation(mv.Numero, $"{mv.Type.Libelle()} de {mv.Materiel.NumInterne}", dernier,
            precedent is null ? null : AffectationApres(precedent));
    }

    /// <summary>
    /// Annule (supprime) un mouvement. S'il s'agit du dernier mouvement du matériel, celui-ci revient à son ancienne affectation
    /// (état donné par le mouvement précédent) ou, au choix ou à défaut de mouvement précédent, au service informatique (en stock).
    /// Une fiche qui ne contenait que ce mouvement est supprimée. Restaurable depuis le journal d'inventaire.
    /// </summary>
    public async Task<string> SupprimerMouvementAsync(int mouvementId, Utilisateur u, CancellationToken ct = default, bool versServiceInformatique = false)
    {
        if (!u.EstGestionnaire) throw new ErreurMetier("Réservé au service informatique.");
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var mv = await db.Mouvements.Include(x => x.Materiel).Include(x => x.Fiche).ThenInclude(f => f!.Mouvements)
            .Include(x => x.DestinationSite).Include(x => x.DestinationPersonne).FirstOrDefaultAsync(x => x.Id == mouvementId, ct)
            ?? throw new ErreurMetier("Mouvement introuvable.");
        var m = mv.Materiel;
        static (DateOnly, int) Ordre(Mouvement x) => OrdreMouvement(x);
        var autres = await db.Mouvements.Include(x => x.DestinationSite).Include(x => x.DestinationPersonne)
            .Where(x => x.MaterielId == m.Id && x.Id != mv.Id).ToListAsync(ct);
        var inst = new InstantaneSuppressionMouvement
        {
            MaterielId = m.Id, Statut = m.Statut, SiteId = m.SiteId, PersonneId = m.PersonneId,
            Mouvement = new InstantaneMouvement(mv.Numero, mv.NumeroOrigine, mv.Type, mv.Date, mv.Expediteur, mv.DestinationSiteId, mv.DestinationPersonneId,
                mv.DestinationLibre, mv.Region, mv.DocumentReference, mv.DateReception, mv.Commentaire, mv.FicheId, mv.CreePar, mv.CreeLe,
                mv.ProfilMicrosoftEfface),
        };
        var maintenant = DateTime.UtcNow;
        var suite = "";
        // Dernier mouvement du matériel : retour à l'ancienne affectation (état donné par le mouvement précédent),
        // ou au service informatique (en stock) si demandé ou s'il n'y a pas de mouvement précédent
        if (autres.All(x => Ordre(x).CompareTo(Ordre(mv)) < 0))
        {
            // Fiche matériel remise comme avant le mouvement : les modifications faites depuis (mot de passe, commentaire…) sont défaites
            var avantAnnulation = InstantaneMateriel.Depuis(m, null);
            var copie = (Materiel)db.Entry(m).CurrentValues.ToObject();
            if (await FicheAvantModificationsAsync(db, m.Id, mv.CreeLe, ct) is { } fiche0)
            {
                var (num, type) = (m.NumInterne, m.Type);
                fiche0.AppliquerChampsA(m);
                (m.NumInterne, m.Type) = (num, type); // identité du matériel inchangée
            }
            var precedent = versServiceInformatique ? null : autres.MaxBy(Ordre);
            var regle = precedent is null ? null : RegleMouvement.Pour(precedent.Type);
            var (statut, site, personne) = regle is null ? (StatutMateriel.EnStock, (int?)null, (int?)null)
                : (regle.StatutResultant, regle.DestinationEstDetenteur ? precedent!.DestinationSiteId : null, regle.DestinationEstDetenteur ? precedent!.DestinationPersonneId : null);
            // Retour au détenteur précédent : la région suit son site ou sa personne
            if (regle?.DestinationEstDetenteur == true && (precedent!.DestinationSite?.RegionId ?? precedent.DestinationPersonne?.RegionId) is { } region)
                m.RegionId = region;
            // Entrée dans le SI annulée, matériel rendu à son détenteur : son profil Microsoft effacé à l'entrée est remis
            if (mv.Type == TypeMouvement.Restitution && regle?.DestinationEstDetenteur == true && string.IsNullOrWhiteSpace(m.ProfilMicrosoft)
                && (mv.ProfilMicrosoftEfface ?? await ProfilEffaceSelonJournalAsync(db, mv, m.NumInterne, ct)) is { } profil)
            {
                m.ProfilMicrosoft = profil;
                inst.ProfilRemis = profil;
            }
            if (statut != m.Statut || site != m.SiteId || personne != m.PersonneId)
            {
                inst.EtatModifie = true;
                (m.Statut, m.SiteId, m.PersonneId, m.ModifieLe) = (statut, site, personne, maintenant);
                suite = (precedent is null
                    ? $" ; {m.NumInterne} revient au service informatique (en stock)"
                    : $" ; {m.NumInterne} revient à « {statut.Libelle()} »{(regle!.DestinationEstDetenteur && (precedent.DestinationSite?.Libelle ?? precedent.DestinationPersonne?.NomComplet) is { } detenteur ? $" ({detenteur})" : "")} comme après le mouvement n° {precedent.Numero}")
                    + (inst.ProfilRemis is { } p ? $", profil Microsoft {p} remis" : "");
            }
            var regions = await db.Regions.ToDictionaryAsync(r => r.Id, r => r.Nom, ct);
            var champs = JournalInventaire.Differences(copie, m, id => id is { } r && regions.TryGetValue(r, out var nom) ? nom : null)
                .Select(c => c.Split(" : ")[0].Replace(" modifié(e)", ""))
                .Where(c => c != "Profil Microsoft" || inst.ProfilRemis is null).ToList();
            if (champs.Count > 0 || inst.ProfilRemis is not null)
            {
                inst.EtatMateriel = avantAnnulation;
                m.ModifieLe = maintenant;
            }
            if (champs.Count > 0) suite += $" ; fiche matériel remise comme avant le mouvement ({string.Join(", ", champs)})";
        }
        // Fiche qui ne contenait que ce mouvement : supprimée avec lui
        var ficheSupprimee = "";
        if (mv.Fiche is { } f && f.Mouvements.All(x => x.Id == mv.Id))
        {
            inst.Fiche = new InstantaneFiche(f.IdPublic, f.Type, f.Annee, f.Numero, f.Code, f.DestinataireNom, f.DestinataireEmail, f.Pdf, f.PdfGenereLe, f.CreePar, f.CreeLe);
            db.Fiches.Remove(f);
            ficheSupprimee = $" ; fiche {f.Code} supprimée";
        }
        var trajet = string.Join(" → ", new[] { mv.Expediteur, mv.DestinationLibelle }.Where(x => !string.IsNullOrWhiteSpace(x)));
        db.Mouvements.Remove(mv);
        db.Journal.Add(new Journal
        {
            Date = maintenant, Utilisateur = u.Signature, Action = JournalInventaire.MouvementSupprime, MaterielId = m.Id,
            Details = JournalInventaire.Tronquer($"Mouvement n° {mv.Numero} – {mv.Type.Libelle()} de {m.NumInterne}{(trajet.Length > 0 ? $" ({trajet})" : "")}{ficheSupprimee}{suite}"),
            Instantane = inst.Serialiser(),
        });
        await db.SaveChangesAsync(ct);
        return $"Mouvement n° {mv.Numero} annulé{ficheSupprimee}{suite}.";
    }

    /// <summary>
    /// N° de facture et d'immobilisation : modifiables aussi avec la consultation de l'inventaire (suivi comptable).
    /// La modification est notée dans le journal d'inventaire et peut être restaurée.
    /// </summary>
    public async Task<bool> ModifierNumerosComptablesAsync(int id, string? numFacture, string? numImmo, Utilisateur u, CancellationToken ct = default)
    {
        if (!u.VoitInventaire) throw new ErreurMetier("Réservé au service informatique et à la consultation de l'inventaire.");
        if (numFacture?.Trim().Length > 400 || numImmo?.Trim().Length > 400) throw new ErreurMetier("Numéro trop long (400 caractères maximum).");
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var m = await db.Materiels.Include(x => x.Personne).Include(x => x.Site).FirstOrDefaultAsync(x => x.Id == id, ct)
            ?? throw new ErreurMetier("Matériel introuvable.");
        var avant = (Materiel)db.Entry(m).CurrentValues.ToObject();
        m.NumFacture = Vide(numFacture);
        m.NumImmo = Vide(numImmo);
        var changements = JournalInventaire.Differences(avant, m, _ => null);
        if (changements.Count == 0) return false;
        m.ModifieLe = DateTime.UtcNow;
        db.Journal.Add(new Journal
        {
            Date = m.ModifieLe, Utilisateur = u.Signature, Action = JournalInventaire.MaterielModifie, MaterielId = m.Id,
            Details = JournalInventaire.Tronquer($"{m.NumInterne} : {string.Join(" ; ", changements)}"),
            Instantane = InstantaneMateriel.Depuis(avant, m.Personne?.Email ?? m.Site?.Email).Serialiser(),
        });
        await db.SaveChangesAsync(ct);
        return true;
    }

    /// <summary>PC portable partagé (« Télétravail Compta 1 »…) : détenteur sans adresse ni compte Microsoft, créé au premier usage.</summary>
    public async Task<Personne> PostePartageAsync(string? nom, CancellationToken ct = default)
    {
        var n = nom?.Trim();
        if (string.IsNullOrEmpty(n)) throw new ErreurMetier("Choisissez le poste partagé.");
        if (n.Length > 200) throw new ErreurMetier("Nom trop long (200 caractères maximum).");
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var p = (await db.Personnes.Where(x => x.Partage).ToListAsync(ct)).FirstOrDefault(x => string.Equals(x.NomComplet, n, StringComparison.OrdinalIgnoreCase));
        if (p is not null) return p;
        p = new Personne { NomComplet = n, Partage = true, SansCompteMicrosoft = true };
        db.Personnes.Add(p);
        await db.SaveChangesAsync(ct);
        return p;
    }

    /// <summary>Postes partagés proposés : ceux de la configuration (« Parc:PostesPartages ») et ceux déjà créés.</summary>
    public async Task<List<string>> PostesPartagesAsync(IEnumerable<string> configures, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var existants = await db.Personnes.Where(x => x.Partage).Select(x => x.NomComplet).ToListAsync(ct);
        return configures.Concat(existants).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    /// <summary>
    /// Mots de passe de session des PC (saisis au traitement d'une demande) : enregistrés dans l'inventaire (journal d'inventaire),
    /// et fiche de la dernière attribution du PC régénérée pour qu'elle les porte. Renvoie le nombre de PC modifiés.
    /// </summary>
    public async Task<int> DefinirMotsDePasseAsync(IReadOnlyDictionary<int, string?> motsDePasse, Utilisateur u, CancellationToken ct = default)
    {
        if (!u.EstGestionnaire) throw new ErreurMetier("Réservé au service informatique.");
        if (motsDePasse.Values.Any(v => v?.Trim().Length > 400)) throw new ErreurMetier("Mot de passe trop long (400 caractères maximum).");
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var ids = motsDePasse.Keys.ToList();
        var pcs = await db.Materiels.Include(m => m.Personne).Include(m => m.Site)
            .Where(m => ids.Contains(m.Id) && (m.Type == TypeMateriel.PcFixe || m.Type == TypeMateriel.PcPortable)).ToListAsync(ct);
        var maintenant = DateTime.UtcNow;
        var modifies = new List<int>();
        foreach (var m in pcs)
        {
            var nouveau = Vide(motsDePasse[m.Id]);
            if (nouveau == m.MotDePasseSession) continue;
            var avant = (Materiel)db.Entry(m).CurrentValues.ToObject();
            m.MotDePasseSession = nouveau;
            m.ModifieLe = maintenant;
            modifies.Add(m.Id);
            db.Journal.Add(new Journal
            {
                Date = maintenant, Utilisateur = u.Signature, Action = JournalInventaire.MaterielModifie, MaterielId = m.Id,
                Details = JournalInventaire.Tronquer($"{m.NumInterne} : {string.Join(" ; ", JournalInventaire.Differences(avant, m, _ => null))} (traitement d'une demande)"),
                Instantane = InstantaneMateriel.Depuis(avant, m.Personne?.Email ?? m.Site?.Email).Serialiser(),
            });
        }
        if (modifies.Count == 0) return 0;
        await db.SaveChangesAsync(ct);
        // Fiche de la dernière attribution de chaque PC : régénérée avec le mot de passe
        var fiches = new HashSet<int>();
        foreach (var id in modifies)
        {
            // Tri en mémoire : PostgreSQL et SQLite ne placent pas les dates vides au même endroit
            var dernier = (await db.Mouvements.Where(x => x.MaterielId == id).ToListAsync(ct)).MaxBy(OrdreMouvement);
            if (dernier is { Type: TypeMouvement.Attribution, FicheId: { } f }) fiches.Add(f);
        }
        foreach (var f in fiches)
        {
            try { await RegenererPdfAsync(f, ct); }
            catch (Exception ex) { log.LogError(ex, "Régénération de la fiche {Id} impossible", f); }
        }
        return modifies.Count;
    }

    /// <summary>Range des PC dans une catégorie (PC Site / PC Enrôlé), ou l'efface ; les autres matériels sont ignorés.</summary>
    public async Task<int> DefinirCategoriePcAsync(IReadOnlyCollection<int> ids, CategoriePc? categorie, Utilisateur u, CancellationToken ct = default)
    {
        if (!u.EstGestionnaire) throw new ErreurMetier("Réservé au service informatique.");
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var pcs = await db.Materiels
            .Where(m => ids.Contains(m.Id) && (m.Type == TypeMateriel.PcFixe || m.Type == TypeMateriel.PcPortable))
            .ToListAsync(ct);
        foreach (var m in pcs)
        {
            m.CategoriePc = categorie;
            m.ModifieLe = DateTime.UtcNow;
        }
        db.Journal.Add(new Journal
        {
            Date = DateTime.UtcNow, Utilisateur = u.Signature, Action = "Catégorie PC",
            Details = $"{categorie?.Libelle() ?? "non renseignée"} : {string.Join(", ", pcs.Select(m => m.NumInterne))}",
        });
        await db.SaveChangesAsync(ct);
        return pcs.Count;
    }

    public async Task RegenererPdfAsync(int ficheId, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var fiche = await ChargerFiche(db).FirstAsync(f => f.Id == ficheId, ct);
        fiche.Pdf = generateur.Generer(fiche);
        fiche.PdfGenereLe = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
    }

    public static IQueryable<Fiche> ChargerFiche(ParcDbContext db) => db.Fiches
        .Include(f => f.Mouvements).ThenInclude(m => m.Materiel)
        .Include(f => f.Mouvements).ThenInclude(m => m.DestinationSite)
        .Include(f => f.Mouvements).ThenInclude(m => m.DestinationPersonne)
        .AsSplitQuery();

    private static string? Vide(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();
}
