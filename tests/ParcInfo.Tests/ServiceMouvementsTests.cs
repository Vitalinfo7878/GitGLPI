using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using ParcInfo.Web.Data;
using ParcInfo.Web.Domain;
using ParcInfo.Web.Services;

namespace ParcInfo.Tests;

[Collection("Chiffrement")]
public sealed class ServiceMouvementsTests : IDisposable
{
    private readonly BaseDeTest _fabrique = new();
    private readonly ServiceMouvements _service;

    private static readonly Utilisateur Informatique = new("Service Informatique", "informatique@vitalrest.com", true);

    public ServiceMouvementsTests()
    {
        _service = new ServiceMouvements(_fabrique, new GenerateurFiche(), NullLogger<ServiceMouvements>.Instance);
    }

    public void Dispose() => _fabrique.Dispose();

    private (int Pc, int Ecran, int Personne) Donnees()
    {
        using var db = _fabrique.CreateDbContext();
        var p = new Personne { NomComplet = "Camille TEST", Email = "camille.test@vitalrest.com" };
        var pc = new Materiel { NumInterne = "PC0001", Type = TypeMateriel.PcFixe, Statut = StatutMateriel.EnStock, MotDePasseSession = "secret" };
        var ecran = new Materiel { NumInterne = "E0001", Type = TypeMateriel.Ecran, Statut = StatutMateriel.EnStock };
        db.AddRange(p, pc, ecran);
        db.Mouvements.Add(new Mouvement { Numero = 100, Materiel = pc, Type = TypeMouvement.EntreeInitiale });
        db.SaveChanges();
        return (pc.Id, ecran.Id, p.Id);
    }

    [Fact]
    public async Task Attribution_puis_restitution()
    {
        var (pc, ecran, personne) = Donnees();

        var r = await _service.CreerMouvementsAsync(new DemandeMouvement
        {
            Type = TypeMouvement.Attribution, MaterielIds = [pc, ecran], DestinationPersonneId = personne,
        }, Informatique);

        Assert.Equal([101, 102], r.Numeros);
        Assert.NotNull(r.Fiche);
        Assert.Equal("FIA" + DateTime.Today.Year + " 0101", r.Fiche!.Code);
        Assert.Equal("camille.test@vitalrest.com", r.Fiche.DestinataireEmail);
        Assert.Null(r.Avertissement);

        await using (var db = _fabrique.CreateDbContext())
        {
            var m = await db.Materiels.FindAsync(pc);
            Assert.Equal(StatutMateriel.Attribue, m!.Statut);
            Assert.Equal(personne, m.PersonneId);
            Assert.NotNull((await db.Fiches.SingleAsync()).Pdf);
            Assert.Empty(await db.Courriels.ToListAsync()); // aucun mail envoyé au destinataire
        }

        var retour = await _service.CreerMouvementsAsync(new DemandeMouvement { Type = TypeMouvement.Restitution, MaterielIds = [pc] }, Informatique);
        Assert.Equal(TypeFiche.Restitution, retour.Fiche!.Type);
        await using (var db = _fabrique.CreateDbContext())
        {
            var m = await db.Materiels.FindAsync(pc);
            Assert.Equal(StatutMateriel.EnStock, m!.Statut);
            Assert.Null(m.PersonneId);
            var mv = await db.Mouvements.SingleAsync(x => x.Numero == retour.Numeros[0]);
            Assert.Equal("Camille TEST", mv.Expediteur);
            Assert.Equal(RegleMouvement.ServiceInformatique, mv.DestinationLibre);
        }
    }

    [Fact]
    public async Task Mouvement_impossible_depuis_ce_statut()
    {
        var (pc, _, _) = Donnees();
        var ex = await Assert.ThrowsAsync<ErreurMetier>(() =>
            _service.CreerMouvementsAsync(new DemandeMouvement { Type = TypeMouvement.Restitution, MaterielIds = [pc] }, Informatique));
        Assert.Contains("PC0001", ex.Message);
    }

    [Fact]
    public async Task Attribution_sans_destinataire_refusee()
    {
        var (pc, _, _) = Donnees();
        await Assert.ThrowsAsync<ErreurMetier>(() =>
            _service.CreerMouvementsAsync(new DemandeMouvement { Type = TypeMouvement.Attribution, MaterielIds = [pc] }, Informatique));
    }

    [Fact]
    public async Task Attribution_exige_l_adresse_mail_du_destinataire()
    {
        var (pc, _, _) = Donnees();
        int site;
        await using (var db = _fabrique.CreateDbContext())
        {
            var s = new Site { Code = "586" };
            db.Sites.Add(s);
            await db.SaveChangesAsync();
            site = s.Id;
        }
        await Assert.ThrowsAsync<ErreurMetier>(() => _service.CreerMouvementsAsync(new DemandeMouvement
        {
            Type = TypeMouvement.Attribution, MaterielIds = [pc], DestinationSiteId = site,
        }, Informatique));
        await Assert.ThrowsAsync<ErreurMetier>(() => _service.CreerMouvementsAsync(new DemandeMouvement
        {
            Type = TypeMouvement.Attribution, MaterielIds = [pc], DestinationSiteId = site, EmailDetenteur = "pas-une-adresse",
        }, Informatique));

        var r = await _service.CreerMouvementsAsync(new DemandeMouvement
        {
            Type = TypeMouvement.Attribution, MaterielIds = [pc], DestinationSiteId = site, EmailDetenteur = "Site586@Vitalrest.com",
        }, Informatique);
        Assert.Equal("site586@vitalrest.com", r.Fiche!.DestinataireEmail);
        await using var verif = _fabrique.CreateDbContext();
        Assert.Equal("site586@vitalrest.com", (await verif.Sites.SingleAsync()).Email); // enregistrée sur le site
    }

    [Fact]
    public async Task Reception_d_achat_numerote_dans_la_nomenclature()
    {
        Donnees();
        var incomplet = await Assert.ThrowsAsync<ErreurMetier>(() => _service.ReceptionnerAchatAsync(new DemandeAchat
        {
            Materiels = [new() { Type = TypeMateriel.PcFixe, NumSerie = "S1", NumFacture = "F1" }, new() { Type = TypeMateriel.Ecran }],
        }, Informatique));
        Assert.Equal("À renseigner : le fournisseur ; le nom du PC (ligne 1) ; le n° de série (ligne 2) ; le n° de facture (ligne 2).", incomplet.Message);
        var r = await _service.ReceptionnerAchatAsync(new DemandeAchat
        {
            Fournisseur = "AMAZON",
            Materiels = [new() { Type = TypeMateriel.PcFixe, NumInterne = "PC0444", Modele = "Lenovo M75q", NumSerie = "S1", NumFacture = "F1" },
                new() { Type = TypeMateriel.PcPortable, NumInterne = "po0012", NumSerie = "S2", NumFacture = "F1" },
                new() { Type = TypeMateriel.Ecran, NumSerie = "S3", NumFacture = "F1" }],
        }, Informatique);
        Assert.Equal(TypeFiche.Achat, r.Fiche!.Type);
        await using var db = _fabrique.CreateDbContext();
        var nums = await db.Materiels.Where(m => m.Statut == StatutMateriel.EnStock).Select(m => m.NumInterne).OrderBy(n => n).ToListAsync();
        Assert.Equal(["E0001", "E0002", "PC0001", "PC0444", "PO0012"], nums);
        // Pas de catégorie à la réception : elle est donnée à l'attribution
        Assert.False(await db.Materiels.AnyAsync(m => m.NumSerie != null && m.CategoriePc != null));
    }

    [Fact]
    public async Task Categorie_du_pc_donnee_a_l_attribution_selon_le_detenteur()
    {
        var (pc, ecran, personne) = Donnees();
        var site = SiteDeTest();
        await _service.CreerMouvementsAsync(new DemandeMouvement { Type = TypeMouvement.Attribution, MaterielIds = [pc, ecran], DestinationSiteId = site }, Informatique);
        await using (var db = _fabrique.CreateDbContext())
        {
            Assert.Equal(CategoriePc.Site, (await db.Materiels.FindAsync(pc))!.CategoriePc);
            Assert.Null((await db.Materiels.FindAsync(ecran))!.CategoriePc); // jamais sur un écran
        }
        await _service.CreerMouvementsAsync(new DemandeMouvement { Type = TypeMouvement.Attribution, MaterielIds = [pc], DestinationPersonneId = personne }, Informatique);
        await using (var db = _fabrique.CreateDbContext())
            Assert.Equal(CategoriePc.Enrole, (await db.Materiels.FindAsync(pc))!.CategoriePc);
    }

    [Fact]
    public async Task Reception_d_achat_notifiee_aux_abonnes()
    {
        Donnees();
        await using (var db = _fabrique.CreateDbContext())
        {
            db.DroitsAcces.AddRange(new DroitAcces { Email = "pierre.fragata@vitalrest.com", NotifReceptionAchat = true },
                new DroitAcces { Email = "lamine.cisse@vitalrest.com", Gestionnaire = true });
            await db.SaveChangesAsync();
        }
        var notifications = new ServiceNotifications(new EnvoiCourrielSimule(NullLogger<EnvoiCourrielSimule>.Instance), _fabrique,
            new OptionsMessagerie { UrlApplication = "https://parc.test" }, NullLogger<ServiceNotifications>.Instance);
        var service = new ServiceMouvements(_fabrique, new GenerateurFiche(), NullLogger<ServiceMouvements>.Instance, notifications);

        var r = await service.ReceptionnerAchatAsync(new DemandeAchat
        {
            Fournisseur = "AMAZON", DocumentReference = "CMD-42",
            Materiels = [new() { Type = TypeMateriel.Ecran, Modele = "Dell P2422H", NumSerie = "CN-ABC", NumFacture = "FA-001" }],
        }, Informatique);
        Assert.Null(r.Avertissement);
        await service.AjouterMaterielNonInventorieAsync(new MaterielNonInventorie { Type = TypeMateriel.Ecran, NumSerie = "X" }, Informatique);

        await using var lecture = _fabrique.CreateDbContext();
        var mail = Assert.Single(await lecture.Courriels.ToListAsync());
        Assert.Equal("pierre.fragata@vitalrest.com", mail.Destinataire);
        Assert.Equal("Réception d'achat : 1 matériel – AMAZON", mail.Sujet);
        foreach (var attendu in new[] { "E0002", "Dell P2422H", "CN-ABC", "FA-001", "CMD-42", r.Fiche!.Code, "https://parc.test/inventaire?statut=EnStock" })
            Assert.Contains(attendu, mail.CorpsHtml);
    }

    [Fact]
    public void Prochain_numero_interne()
    {
        Assert.Equal("PC0444", ServiceMouvements.ProchainNumero("PC", ["PC0443", "PC0099", "PCANCIEN2", "PO0500"]));
        Assert.Equal("PO0001", ServiceMouvements.ProchainNumero("PO", []));
    }

    [Fact]
    public async Task Suppression_d_un_materiel_et_de_son_historique()
    {
        var (pc, ecran, personne) = Donnees();
        var r = await _service.CreerMouvementsAsync(new DemandeMouvement
        {
            Type = TypeMouvement.Attribution, MaterielIds = [pc, ecran], DestinationPersonneId = personne,
        }, Informatique);
        await using (var db = _fabrique.CreateDbContext())
        {
            db.Tickets.Add(new Ticket { Numero = 1, Titre = "Écran HS", MaterielId = pc, MaterielReference = "PC0001" });
            await db.SaveChangesAsync();
        }

        await Assert.ThrowsAsync<ErreurMetier>(() => _service.SupprimerMaterielAsync(pc, new Utilisateur("Autre", "autre@vitalrest.com", false)));
        await _service.SupprimerMaterielAsync(pc, Informatique);

        await using (var db = _fabrique.CreateDbContext())
        {
            Assert.Null(await db.Materiels.FindAsync(pc));
            Assert.DoesNotContain(await db.Mouvements.ToListAsync(), m => m.MaterielId == pc);
            Assert.Single(await db.Mouvements.Where(m => m.MaterielId == ecran && m.Type == TypeMouvement.Attribution).ToListAsync());
            Assert.Single(await db.Fiches.ToListAsync()); // la fiche émise est conservée
            var t = await db.Tickets.SingleAsync();
            Assert.Null(t.MaterielId);
            Assert.Equal("PC0001", t.MaterielReference);
            Assert.Contains(await db.Journal.ToListAsync(), j => j.Action == "Matériel supprimé" && j.Details!.StartsWith("PC0001"));
        }
        Assert.NotNull(r.Fiche);
    }

    [Fact]
    public async Task Categorie_pc_appliquee_aux_seuls_pc()
    {
        var (pc, ecran, _) = Donnees();
        Assert.Equal(1, await _service.DefinirCategoriePcAsync([pc, ecran], CategoriePc.Enrole, Informatique));
        await using var db = _fabrique.CreateDbContext();
        Assert.Equal(CategoriePc.Enrole, (await db.Materiels.FindAsync(pc))!.CategoriePc);
        Assert.Null((await db.Materiels.FindAsync(ecran))!.CategoriePc);
    }

    [Fact]
    public async Task Materiel_non_inventorie_entre_en_stock()
    {
        Donnees();
        var incomplet = await Assert.ThrowsAsync<ErreurMetier>(() =>
            _service.AjouterMaterielNonInventorieAsync(new MaterielNonInventorie { Type = TypeMateriel.PcPortable }, Informatique));
        Assert.Equal("À renseigner : le nom du PC ; le n° de série.", incomplet.Message);
        await Assert.ThrowsAsync<ErreurMetier>(() =>
            _service.AjouterMaterielNonInventorieAsync(new MaterielNonInventorie { Type = TypeMateriel.PcFixe, NumInterne = "pc0001", NumSerie = "X" }, Informatique));

        var ecran = await _service.AjouterMaterielNonInventorieAsync(
            new MaterielNonInventorie { Type = TypeMateriel.Ecran, NumSerie = "CN123", Provenance = "Retrouvé au site 087" }, Informatique);
        Assert.Equal("E0002", ecran.NumInterne);
        await using var db = _fabrique.CreateDbContext();
        var m = await db.Materiels.Include(x => x.Mouvements).SingleAsync(x => x.Id == ecran.Id);
        Assert.Equal(StatutMateriel.EnStock, m.Statut);
        var mv = Assert.Single(m.Mouvements);
        Assert.Equal(TypeMouvement.EntreeInitiale, mv.Type);
        Assert.Equal(101, mv.Numero);
        Assert.Equal("Retrouvé au site 087", mv.Expediteur);
        Assert.Null(mv.FicheId);
    }

    [Fact]
    public void Numero_interne_suivant_propose()
    {
        Assert.Equal("PC0455", ServiceMouvements.ProchainNumero("PC", ["PC0453", "PC0454", "PO0999", "PC0012-DOUBLON-L3"]));
        Assert.Equal("PC0456", ServiceMouvements.ProchainNumero("PC", ["PC0454", "PC0455"])); // n° déjà réservés sur la réception
        Assert.Equal("E0001", ServiceMouvements.ProchainNumero("E", []));
    }

    [Fact]
    public async Task Correction_du_detenteur_sans_fiche()
    {
        var (pc, ecran, personne) = Donnees();
        int autre;
        await using (var db = _fabrique.CreateDbContext())
        {
            var p = new Personne { NomComplet = "Dominique AUTRE", Email = "dominique.autre@vitalrest.com" };
            db.Personnes.Add(p);
            await db.SaveChangesAsync();
            autre = p.Id;
        }
        // Matériel en stock : une correction n'a pas lieu d'être (attribution normale avec fiche)
        await Assert.ThrowsAsync<ErreurMetier>(() => _service.CreerMouvementsAsync(new DemandeMouvement
            { Type = TypeMouvement.Attribution, MaterielIds = [pc], DestinationPersonneId = autre, Correction = true }, Informatique));

        await _service.CreerMouvementsAsync(new DemandeMouvement { Type = TypeMouvement.Attribution, MaterielIds = [pc], DestinationPersonneId = personne }, Informatique);
        var r = await _service.CreerMouvementsAsync(new DemandeMouvement
            { Type = TypeMouvement.Attribution, MaterielIds = [pc], DestinationPersonneId = autre, Expediteur = "Camille TEST", Correction = true, Commentaire = "Erreur d'import" }, Informatique);

        Assert.Null(r.Fiche);
        await using var db2 = _fabrique.CreateDbContext();
        Assert.Equal(autre, (await db2.Materiels.FindAsync(pc))!.PersonneId);
        Assert.Equal(1, await db2.Fiches.CountAsync()); // seule la fiche de la première attribution
        var mv = await db2.Mouvements.SingleAsync(m => m.Numero == r.Numeros[0]);
        Assert.Equal($"{ServiceMouvements.MentionCorrection} — Erreur d'import", mv.Commentaire);
        Assert.Equal("Camille TEST", mv.Expediteur);
        Assert.True(await db2.Journal.AnyAsync(j => j.Action == "Correction du détenteur"));
    }

    [Fact]
    public async Task Suppression_annulee_depuis_le_journal()
    {
        var (pc, _, personne) = Donnees();
        var r = await _service.CreerMouvementsAsync(new DemandeMouvement { Type = TypeMouvement.Attribution, MaterielIds = [pc], DestinationPersonneId = personne }, Informatique);
        int demande;
        await using (var db = _fabrique.CreateDbContext())
        {
            var d = new Demande { Numero = 592, DemandeurNom = "Camille TEST", CreeLe = DateTime.UtcNow, ModifieLe = DateTime.UtcNow };
            d.Materiels.Add(new DemandeMateriel { MaterielId = pc, Le = DateTime.UtcNow, Par = "Informatique" });
            db.Demandes.Add(d);
            await db.SaveChangesAsync();
            demande = d.Id;
        }
        await _service.SupprimerMaterielAsync(pc, Informatique);

        int journal;
        await using (var db = _fabrique.CreateDbContext())
        {
            Assert.False(await db.Materiels.AnyAsync(x => x.Id == pc));
            var j = await db.Journal.SingleAsync(x => x.Action == JournalInventaire.MaterielSupprime);
            if (ChiffrementSecrets.Actif) Assert.DoesNotContain("secret", j.Instantane!); // mot de passe chiffré dans le journal, comme en base
            journal = j.Id;
        }
        await Assert.ThrowsAsync<ErreurMetier>(() => _service.RestaurerAsync(journal, new Utilisateur("Thomas", "thomas@vitalrest.com", false)));

        Assert.Contains("2 mouvement(s)", await _service.RestaurerAsync(journal, Informatique));
        await Assert.ThrowsAsync<ErreurMetier>(() => _service.RestaurerAsync(journal, Informatique)); // une seule fois

        await using var db2 = _fabrique.CreateDbContext();
        var m = await db2.Materiels.Include(x => x.Mouvements).ThenInclude(x => x.Fiche).SingleAsync(x => x.NumInterne == "PC0001");
        Assert.Equal(pc, m.Id); // même identifiant : l'historique du journal reste rattaché
        Assert.True(await db2.DemandesMateriels.AnyAsync(x => x.DemandeId == demande && x.MaterielId == pc)); // demande rattachée à nouveau
        Assert.Equal("secret", m.MotDePasseSession);
        Assert.Equal(StatutMateriel.Attribue, m.Statut);
        Assert.Equal(personne, m.PersonneId);
        Assert.Equal([100, 101], m.Mouvements.Select(x => x.Numero).Order());
        Assert.Equal(r.Fiche!.Code, m.Mouvements.Single(x => x.Numero == 101).Fiche!.Code); // la fiche conservée est rattachée à nouveau
        var trace = await db2.Journal.SingleAsync(x => x.Action == JournalInventaire.MaterielRestaure);
        Assert.Equal(m.Id, trace.MaterielId);
        Assert.NotNull((await db2.Journal.SingleAsync(x => x.Id == journal)).RestaureLe);

        // Le matériel restauré reçoit de nouveaux mouvements normalement (identifiants et numéros sans conflit)
        await _service.CreerMouvementsAsync(new DemandeMouvement { Type = TypeMouvement.Restitution, MaterielIds = [pc] }, Informatique);
        Assert.Equal("E0002", (await _service.AjouterMaterielNonInventorieAsync(new MaterielNonInventorie { Type = TypeMateriel.Ecran, NumSerie = "Y" }, Informatique)).NumInterne);
    }

    [Fact]
    public async Task Modification_annulee_puis_retablie()
    {
        var (pc, _, _) = Donnees();
        int journal;
        await using (var db = _fabrique.CreateDbContext())
        {
            // Comme la fiche matériel : instantané de l'état d'avant, puis modification
            var m = await db.Materiels.SingleAsync(x => x.Id == pc);
            var avant = InstantaneMateriel.Depuis(m, null).Serialiser();
            m.Modele = "Dell OptiPlex"; m.NumSerie = "SN-NOUVEAU"; m.MotDePasseSession = "autre"; m.AChanger = true;
            var j = new Journal { Date = DateTime.UtcNow, Utilisateur = "Informatique", Action = JournalInventaire.MaterielModifie, MaterielId = pc, Instantane = avant };
            db.Journal.Add(j);
            await db.SaveChangesAsync();
            journal = j.Id;
        }

        Assert.Contains("valeur(s) restaurée(s)", await _service.RestaurerAsync(journal, Informatique));
        int restauration;
        await using (var db = _fabrique.CreateDbContext())
        {
            var m = await db.Materiels.SingleAsync(x => x.Id == pc);
            Assert.Null(m.Modele);
            Assert.Null(m.NumSerie);
            Assert.Equal("secret", m.MotDePasseSession);
            Assert.False(m.AChanger);
            var trace = await db.Journal.SingleAsync(x => x.Action == JournalInventaire.MaterielRestaure);
            Assert.Contains("Modèle : Dell OptiPlex → —", trace.Details);
            Assert.Contains("Mot de passe de session modifié(e)", trace.Details);
            restauration = trace.Id;
        }

        // La restauration s'annule à son tour
        await _service.RestaurerAsync(restauration, Informatique);
        await using var db2 = _fabrique.CreateDbContext();
        var apres = await db2.Materiels.SingleAsync(x => x.Id == pc);
        Assert.Equal("Dell OptiPlex", apres.Modele);
        Assert.Equal("autre", apres.MotDePasseSession);
    }

    [Fact]
    public async Task Restauration_refusee_si_le_numero_interne_est_repris()
    {
        var (pc, _, _) = Donnees();
        await _service.SupprimerMaterielAsync(pc, Informatique);
        await _service.AjouterMaterielNonInventorieAsync(new MaterielNonInventorie { Type = TypeMateriel.PcFixe, NumInterne = "PC0001", NumSerie = "X" }, Informatique);
        await using var db = _fabrique.CreateDbContext();
        var journal = (await db.Journal.SingleAsync(x => x.Action == JournalInventaire.MaterielSupprime)).Id;
        var ex = await Assert.ThrowsAsync<ErreurMetier>(() => _service.RestaurerAsync(journal, Informatique));
        Assert.Contains("PC0001", ex.Message);
    }

    [Fact]
    public async Task Doublon_d_attribution_supprime_puis_restaure()
    {
        var (pc, _, personne) = Donnees();
        var a1 = await _service.CreerMouvementsAsync(new DemandeMouvement { Type = TypeMouvement.Attribution, MaterielIds = [pc], DestinationPersonneId = personne }, Informatique);
        var a2 = await _service.CreerMouvementsAsync(new DemandeMouvement { Type = TypeMouvement.Attribution, MaterielIds = [pc], DestinationPersonneId = personne }, Informatique);
        int doublon;
        await using (var db = _fabrique.CreateDbContext())
            doublon = (await db.Mouvements.SingleAsync(x => x.Numero == a2.Numeros[0])).Id;

        await Assert.ThrowsAsync<ErreurMetier>(() => _service.SupprimerMouvementAsync(doublon, new Utilisateur("Thomas", "thomas@vitalrest.com", false)));
        var message = await _service.SupprimerMouvementAsync(doublon, Informatique);
        Assert.Contains($"fiche {a2.Fiche!.Code} supprimée", message);
        Assert.DoesNotContain("revient", message); // même état qu'après le premier : rien ne change

        int journal;
        await using (var db = _fabrique.CreateDbContext())
        {
            Assert.Equal([100, a1.Numeros[0]], await db.Mouvements.Where(x => x.MaterielId == pc).OrderBy(x => x.Numero).Select(x => x.Numero).ToListAsync());
            var m = await db.Materiels.FindAsync(pc);
            Assert.Equal((StatutMateriel.Attribue, personne), (m!.Statut, m.PersonneId));
            Assert.False(await db.Fiches.AnyAsync(f => f.Code == a2.Fiche.Code));
            Assert.True(await db.Fiches.AnyAsync(f => f.Code == a1.Fiche!.Code));
            journal = (await db.Journal.SingleAsync(j => j.Action == JournalInventaire.MouvementSupprime)).Id;
        }

        // Restauration : même numéro, même fiche (PDF compris)
        await _service.RestaurerAsync(journal, Informatique);
        await using var db2 = _fabrique.CreateDbContext();
        var restaure = await db2.Mouvements.Include(x => x.Fiche).SingleAsync(x => x.Numero == a2.Numeros[0]);
        Assert.Equal(a2.Fiche.Code, restaure.Fiche!.Code);
        Assert.NotNull(restaure.Fiche.Pdf);
        Assert.Equal(personne, restaure.DestinationPersonneId);
        Assert.True(await db2.Journal.AnyAsync(j => j.Action == JournalInventaire.MouvementRestaure && j.MaterielId == pc));
    }

    [Fact]
    public async Task Dernier_mouvement_supprime_le_materiel_reprend_l_etat_precedent()
    {
        var (pc, _, personne) = Donnees();
        await _service.CreerMouvementsAsync(new DemandeMouvement { Type = TypeMouvement.Attribution, MaterielIds = [pc], DestinationPersonneId = personne }, Informatique);
        var retour = await _service.CreerMouvementsAsync(new DemandeMouvement { Type = TypeMouvement.Restitution, MaterielIds = [pc] }, Informatique);
        int id;
        await using (var db = _fabrique.CreateDbContext())
            id = (await db.Mouvements.SingleAsync(x => x.Numero == retour.Numeros[0])).Id;

        var message = await _service.SupprimerMouvementAsync(id, Informatique);
        Assert.Contains("revient à « Attribué » (Camille TEST)", message);
        await using (var db = _fabrique.CreateDbContext())
        {
            var m = await db.Materiels.FindAsync(pc);
            Assert.Equal((StatutMateriel.Attribue, personne), (m!.Statut, m.PersonneId));
        }

        // Restaurer le retour remet le matériel en stock
        await using (var db = _fabrique.CreateDbContext())
            await _service.RestaurerAsync((await db.Journal.SingleAsync(j => j.Action == JournalInventaire.MouvementSupprime)).Id, Informatique);
        await using var db2 = _fabrique.CreateDbContext();
        var apres = await db2.Materiels.FindAsync(pc);
        Assert.Equal((StatutMateriel.EnStock, (int?)null), (apres!.Statut, apres.PersonneId));
    }

    private int SiteDeTest()
    {
        using var db = _fabrique.CreateDbContext();
        var site = new Site { Code = "087", Nom = "EHPAD TEST", Email = "site087@vitalrest.com" };
        db.Sites.Add(site); db.SaveChanges();
        return site.Id;
    }

    private int IdMouvement(int numero)
    {
        using var db = _fabrique.CreateDbContext();
        return db.Mouvements.Single(x => x.Numero == numero).Id;
    }

    private async Task<(StatutMateriel, int?, int?)> Etat(int materiel)
    {
        await using var db = _fabrique.CreateDbContext();
        var m = await db.Materiels.FindAsync(materiel);
        return (m!.Statut, m.SiteId, m.PersonneId);
    }

    [Fact]
    public async Task Annulation_remet_l_ancienne_affectation_ou_le_service_informatique()
    {
        var (pc, _, personne) = Donnees();
        var site = SiteDeTest();
        await _service.CreerMouvementsAsync(new DemandeMouvement { Type = TypeMouvement.Attribution, MaterielIds = [pc], DestinationPersonneId = personne }, Informatique);
        var versSite = await _service.CreerMouvementsAsync(new DemandeMouvement { Type = TypeMouvement.Attribution, MaterielIds = [pc], DestinationSiteId = site }, Informatique);

        // Aperçu : dernier mouvement, ancienne affectation = la personne
        var apercu = await _service.ApercuAnnulationAsync(IdMouvement(versSite.Numeros[0]));
        Assert.True(apercu.EstDernier);
        Assert.Equal("Camille TEST", apercu.AncienneAffectation);

        // Par défaut : retour à l'ancienne affectation
        var message = await _service.SupprimerMouvementAsync(IdMouvement(versSite.Numeros[0]), Informatique);
        Assert.StartsWith($"Mouvement n° {versSite.Numeros[0]} annulé", message);
        Assert.Equal((StatutMateriel.Attribue, (int?)null, (int?)personne), await Etat(pc));

        // Au choix : retour au service informatique (en stock)
        var autre = await _service.CreerMouvementsAsync(new DemandeMouvement { Type = TypeMouvement.Attribution, MaterielIds = [pc], DestinationSiteId = site }, Informatique);
        message = await _service.SupprimerMouvementAsync(IdMouvement(autre.Numeros[0]), Informatique, versServiceInformatique: true);
        Assert.Contains("revient au service informatique (en stock)", message);
        Assert.Equal((StatutMateriel.EnStock, (int?)null, (int?)null), await Etat(pc));

        // Mouvement qui n'est pas le dernier : l'affectation actuelle ne change pas
        var a1 = await _service.CreerMouvementsAsync(new DemandeMouvement { Type = TypeMouvement.Attribution, MaterielIds = [pc], DestinationPersonneId = personne }, Informatique);
        await _service.CreerMouvementsAsync(new DemandeMouvement { Type = TypeMouvement.Attribution, MaterielIds = [pc], DestinationSiteId = site }, Informatique);
        Assert.False((await _service.ApercuAnnulationAsync(IdMouvement(a1.Numeros[0]))).EstDernier);
        Assert.DoesNotContain("revient", await _service.SupprimerMouvementAsync(IdMouvement(a1.Numeros[0]), Informatique));
        Assert.Equal((StatutMateriel.Attribue, (int?)site, (int?)null), await Etat(pc));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)] // entrée enregistrée avant la mémorisation du profil sur le mouvement : retrouvé dans le journal
    public async Task Annulation_d_une_entree_remet_le_profil_Microsoft(bool ancienneEntree)
    {
        var (pc, _, personne) = Donnees();
        await _service.CreerMouvementsAsync(new DemandeMouvement { Type = TypeMouvement.Attribution, MaterielIds = [pc], DestinationPersonneId = personne }, Informatique);
        await using (var db = _fabrique.CreateDbContext())
        {
            (await db.Materiels.FindAsync(pc))!.ProfilMicrosoft = "camille.test@vitalrest.com";
            await db.SaveChangesAsync();
        }
        var entree = await _service.CreerMouvementsAsync(new DemandeMouvement { Type = TypeMouvement.Restitution, MaterielIds = [pc] }, Informatique);
        var id = IdMouvement(entree.Numeros[0]);
        await using (var db = _fabrique.CreateDbContext())
        {
            Assert.Null((await db.Materiels.FindAsync(pc))!.ProfilMicrosoft);
            if (ancienneEntree)
            {
                (await db.Mouvements.FindAsync(id))!.ProfilMicrosoftEfface = null;
                await db.SaveChangesAsync();
            }
        }

        var message = await _service.SupprimerMouvementAsync(id, Informatique);
        Assert.Contains("profil Microsoft camille.test@vitalrest.com remis", message);
        await using (var db = _fabrique.CreateDbContext())
        {
            var m = await db.Materiels.FindAsync(pc);
            Assert.Equal((StatutMateriel.Attribue, (int?)personne, "camille.test@vitalrest.com"), (m!.Statut, m.PersonneId, m.ProfilMicrosoft));
        }

        // Restaurer l'entrée annulée efface de nouveau le profil
        await using (var db = _fabrique.CreateDbContext())
            await _service.RestaurerAsync((await db.Journal.SingleAsync(j => j.Action == JournalInventaire.MouvementSupprime)).Id, Informatique);
        await using (var db = _fabrique.CreateDbContext())
            Assert.Null((await db.Materiels.FindAsync(pc))!.ProfilMicrosoft);
    }

    [Fact]
    public async Task Annulation_remet_la_fiche_materiel_comme_avant_le_mouvement()
    {
        var (pc, _, personne) = Donnees(); // mot de passe de session « secret »
        await _service.CreerMouvementsAsync(new DemandeMouvement { Type = TypeMouvement.Attribution, MaterielIds = [pc], DestinationPersonneId = personne }, Informatique);
        var entree = await _service.CreerMouvementsAsync(new DemandeMouvement { Type = TypeMouvement.Restitution, MaterielIds = [pc] }, Informatique);
        // Après l'entrée, la fiche est vidée (mot de passe effacé, enregistré dans le journal)
        Assert.Equal(1, await _service.DefinirMotsDePasseAsync(new Dictionary<int, string?> { [pc] = null }, Informatique));

        var message = await _service.SupprimerMouvementAsync(IdMouvement(entree.Numeros[0]), Informatique);
        Assert.Contains("fiche matériel remise comme avant le mouvement (Mot de passe de session)", message);
        await using (var db = _fabrique.CreateDbContext())
        {
            var m = await db.Materiels.FindAsync(pc);
            Assert.Equal((StatutMateriel.Attribue, (int?)personne, "secret"), (m!.Statut, m.PersonneId, m.MotDePasseSession));
        }

        // Défaire l'annulation : l'entrée revient avec la fiche telle qu'elle était
        await using (var db = _fabrique.CreateDbContext())
            await _service.RestaurerAsync((await db.Journal.SingleAsync(j => j.Action == JournalInventaire.MouvementSupprime)).Id, Informatique);
        await using (var db = _fabrique.CreateDbContext())
        {
            var m = await db.Materiels.FindAsync(pc);
            Assert.Equal((StatutMateriel.EnStock, (string?)null), (m!.Statut, m.MotDePasseSession));
        }
    }

    [Fact]
    public async Task Mot_de_passe_saisi_au_traitement_dans_l_inventaire_et_sur_la_fiche()
    {
        var (pc, ecran, personne) = Donnees();
        var a = await _service.CreerMouvementsAsync(new DemandeMouvement { Type = TypeMouvement.Attribution, MaterielIds = [pc, ecran], DestinationPersonneId = personne }, Informatique);
        DateTime? avant;
        await using (var db = _fabrique.CreateDbContext()) avant = (await db.Fiches.FindAsync(a.Fiche!.Id))!.PdfGenereLe;

        await Assert.ThrowsAsync<ErreurMetier>(() => _service.DefinirMotsDePasseAsync(new Dictionary<int, string?> { [pc] = "x" }, new Utilisateur("Thomas", "thomas@vitalrest.com", false)));
        // L'écran est ignoré ; un mot de passe identique ne compte pas
        Assert.Equal(1, await _service.DefinirMotsDePasseAsync(new Dictionary<int, string?> { [pc] = " Vital2026! ", [ecran] = "y" }, Informatique));
        Assert.Equal(0, await _service.DefinirMotsDePasseAsync(new Dictionary<int, string?> { [pc] = "Vital2026!" }, Informatique));

        await using var db2 = _fabrique.CreateDbContext();
        Assert.Equal("Vital2026!", (await db2.Materiels.FindAsync(pc))!.MotDePasseSession);
        Assert.Null((await db2.Materiels.FindAsync(ecran))!.MotDePasseSession);
        var j = await db2.Journal.SingleAsync(x => x.Action == JournalInventaire.MaterielModifie && x.MaterielId == pc);
        Assert.Contains("Mot de passe de session modifié", j.Details);
        Assert.DoesNotContain("Vital2026", j.Details);
        Assert.NotEqual(avant, (await db2.Fiches.FindAsync(a.Fiche.Id))!.PdfGenereLe); // fiche régénérée avec le mot de passe
    }

    [Fact]
    public async Task Annulation_d_une_entree_vers_le_service_informatique_ne_remet_pas_le_profil()
    {
        var (pc, _, personne) = Donnees();
        await _service.CreerMouvementsAsync(new DemandeMouvement { Type = TypeMouvement.Attribution, MaterielIds = [pc], DestinationPersonneId = personne }, Informatique);
        await using (var db = _fabrique.CreateDbContext())
        {
            (await db.Materiels.FindAsync(pc))!.ProfilMicrosoft = "camille.test@vitalrest.com";
            await db.SaveChangesAsync();
        }
        var entree = await _service.CreerMouvementsAsync(new DemandeMouvement { Type = TypeMouvement.Restitution, MaterielIds = [pc] }, Informatique);
        await _service.SupprimerMouvementAsync(IdMouvement(entree.Numeros[0]), Informatique, versServiceInformatique: true);
        await using var db2 = _fabrique.CreateDbContext();
        var m = await db2.Materiels.FindAsync(pc);
        Assert.Equal((StatutMateriel.EnStock, (string?)null), (m!.Statut, m.ProfilMicrosoft));
    }

    [Fact]
    public async Task Annulation_du_seul_mouvement_remet_le_materiel_au_service_informatique()
    {
        var (_, ecran, _) = Donnees(); // aucun mouvement avant l'attribution
        var site = SiteDeTest();
        var a = await _service.CreerMouvementsAsync(new DemandeMouvement { Type = TypeMouvement.Attribution, MaterielIds = [ecran], DestinationSiteId = site }, Informatique);
        var id = IdMouvement(a.Numeros[0]);

        var apercu = await _service.ApercuAnnulationAsync(id);
        Assert.True(apercu.EstDernier);
        Assert.Null(apercu.AncienneAffectation);
        Assert.Contains("revient au service informatique", await _service.SupprimerMouvementAsync(id, Informatique));
        Assert.Equal((StatutMateriel.EnStock, (int?)null, (int?)null), await Etat(ecran));
    }

    [Fact]
    public async Task Historique_du_materiel_d_une_personne()
    {
        var (pc, ecran, camille) = Donnees();
        int dominique, importe;
        await using (var db = _fabrique.CreateDbContext())
        {
            var p = new Personne { NomComplet = "Dominique MARTIN", Email = "dominique.martin@vitalrest.com" };
            var m = new Materiel { NumInterne = "PC0099", Type = TypeMateriel.PcFixe, Statut = StatutMateriel.Attribue, PersonneId = camille }; // repris de l'Excel, sans mouvement
            db.AddRange(p, m);
            await db.SaveChangesAsync();
            (dominique, importe) = (p.Id, m.Id);
        }
        Task Attribuer(int materiel, int personne) => _service.CreerMouvementsAsync(new DemandeMouvement { Type = TypeMouvement.Attribution, MaterielIds = [materiel], DestinationPersonneId = personne }, Informatique);

        await Attribuer(pc, camille);
        await Attribuer(pc, camille); // doublon : une seule période
        await _service.CreerMouvementsAsync(new DemandeMouvement { Type = TypeMouvement.Restitution, MaterielIds = [pc] }, Informatique);
        await Attribuer(pc, dominique);
        await Attribuer(ecran, camille);

        await using var db2 = _fabrique.CreateDbContext();
        var h = await HistoriqueDetenteur.CalculerAsync(db2, [camille], []);
        Assert.Equal(["E0001", "PC0099"], h.Where(x => x.EnCours).Select(x => x.Materiel.NumInterne).Order());
        Assert.Null(h.Single(x => x.Materiel.Id == importe).Arrivee);
        var rendu = Assert.Single(h, x => !x.EnCours);
        Assert.Equal(pc, rendu.Materiel.Id);
        Assert.Equal(TypeMouvement.Restitution, rendu.Depart!.Type);
        Assert.Equal(TypeMouvement.Attribution, rendu.Arrivee!.Type);

        var hd = await HistoriqueDetenteur.CalculerAsync(db2, [dominique], []);
        Assert.Equal(pc, Assert.Single(hd, x => x.EnCours).Materiel.Id);
    }

    [Fact]
    public async Task PC_portable_partage_de_teletravail()
    {
        var (pc, ecran, camille) = Donnees();
        int portable;
        await using (var db = _fabrique.CreateDbContext())
        {
            var m = new Materiel { NumInterne = "PO0120", Type = TypeMateriel.PcPortable, Statut = StatutMateriel.Attribue, PersonneId = camille };
            db.Materiels.Add(m);
            await db.SaveChangesAsync();
            portable = m.Id;
        }
        var poste = await _service.PostePartageAsync(" Télétravail Compta 1 ");
        Assert.Equal(poste.Id, (await _service.PostePartageAsync("télétravail compta 1")).Id); // pas de doublon
        Assert.True(poste.Partage && poste.SansCompteMicrosoft);

        // Changement de détenteur sans adresse mail ; un écran ne peut pas aller sur un poste partagé
        await _service.CreerMouvementsAsync(new DemandeMouvement { Type = TypeMouvement.Attribution, MaterielIds = [portable], DestinationPersonneId = poste.Id, Correction = true }, Informatique);
        var ex = await Assert.ThrowsAsync<ErreurMetier>(() =>
            _service.CreerMouvementsAsync(new DemandeMouvement { Type = TypeMouvement.Attribution, MaterielIds = [ecran], DestinationPersonneId = poste.Id }, Informatique));
        Assert.Contains("seuls des PC portables", ex.Message);

        await using var db2 = _fabrique.CreateDbContext();
        var m2 = await db2.Materiels.Include(x => x.Personne).SingleAsync(x => x.Id == portable);
        Assert.Equal("Télétravail Compta 1", m2.DetenteurLibelle);
        Assert.Null(m2.Personne!.Email);
        Assert.Contains("Télétravail Achat", await _service.PostesPartagesAsync(["Télétravail Achat"]));
        Assert.Contains("Télétravail Compta 1", await _service.PostesPartagesAsync([]));
    }

    [Fact]
    public async Task Consultation_de_l_inventaire_renseigne_les_numeros_comptables()
    {
        var (pc, _, _) = Donnees();
        var thomas = new Utilisateur("Thomas Verchère", "thomas.verchere@groupe-vitalrest.com", false, true) { VoitInventaire = true };
        await Assert.ThrowsAsync<ErreurMetier>(() =>
            _service.ModifierNumerosComptablesAsync(pc, "F-2026-118", "IMMO-42", new Utilisateur("Camille", "camille@vitalrest.com", false)));

        Assert.True(await _service.ModifierNumerosComptablesAsync(pc, " F-2026-118 ", "IMMO-42", thomas));
        Assert.False(await _service.ModifierNumerosComptablesAsync(pc, "F-2026-118", "IMMO-42", thomas)); // rien de changé

        await using var db = _fabrique.CreateDbContext();
        var m = await db.Materiels.FindAsync(pc);
        Assert.Equal(("F-2026-118", "IMMO-42", "secret"), (m!.NumFacture, m.NumImmo, m.MotDePasseSession)); // le reste est intact
        var j = await db.Journal.SingleAsync(x => x.Action == JournalInventaire.MaterielModifie);
        Assert.Equal("PC0001 : N° immobilisation : — → IMMO-42 ; N° de facture : — → F-2026-118", j.Details);

        // Restaurable par le service informatique
        await _service.RestaurerAsync(j.Id, Informatique);
        await using var db2 = _fabrique.CreateDbContext();
        Assert.Null((await db2.Materiels.FindAsync(pc))!.NumFacture);
    }

    [Fact]
    public async Task Entree_dans_le_SI_efface_le_profil_Microsoft_par_defaut()
    {
        var (pc, ecran, camille) = Donnees();
        await using (var db = _fabrique.CreateDbContext())
        {
            await db.Materiels.Where(m => m.Id == pc || m.Id == ecran).ExecuteUpdateAsync(x => x.SetProperty(m => m.ProfilMicrosoft, "camille.test@vitalrest.com"));
        }
        await _service.CreerMouvementsAsync(new DemandeMouvement { Type = TypeMouvement.Attribution, MaterielIds = [pc, ecran], DestinationPersonneId = camille }, Informatique);

        await _service.CreerMouvementsAsync(new DemandeMouvement { Type = TypeMouvement.Restitution, MaterielIds = [pc] }, Informatique);
        await _service.CreerMouvementsAsync(new DemandeMouvement { Type = TypeMouvement.Restitution, MaterielIds = [ecran], EffacerProfilMicrosoft = false }, Informatique);

        await using var db2 = _fabrique.CreateDbContext();
        Assert.Null((await db2.Materiels.FindAsync(pc))!.ProfilMicrosoft);
        Assert.Equal("camille.test@vitalrest.com", (await db2.Materiels.FindAsync(ecran))!.ProfilMicrosoft); // case décochée : conservé
        // L'ancien détenteur reste dans l'historique ; l'effacement est noté au journal
        var retour = await db2.Mouvements.Where(x => x.MaterielId == pc && x.Type == TypeMouvement.Restitution).SingleAsync();
        Assert.Equal("Camille TEST", retour.Expediteur);
        Assert.Contains(await db2.Journal.Select(j => j.Details).ToListAsync(), x => x!.Contains("profil Microsoft effacé : PC0001 (camille.test@vitalrest.com)"));
    }

    [Fact]
    public async Task Modeles_suggeres_par_type()
    {
        await using (var db = _fabrique.CreateDbContext())
        {
            db.Materiels.AddRange(
                new Materiel { NumInterne = "PO0001", Type = TypeMateriel.PcPortable, Modele = "LENOVO - V15 G4 AMN" },
                new Materiel { NumInterne = "PO0002", Type = TypeMateriel.PcPortable, Modele = "Lenovo - V15 G4 AMN " },
                new Materiel { NumInterne = "PO0003", Type = TypeMateriel.PcPortable, Modele = "LENOVO - V15 G4 AMN" },
                new Materiel { NumInterne = "PO0004", Type = TypeMateriel.PcPortable, Modele = "HP ProBook 450 G9" },
                new Materiel { NumInterne = "PO0005", Type = TypeMateriel.PcPortable, Modele = " " },
                new Materiel { NumInterne = "PC0001", Type = TypeMateriel.PcFixe, Modele = "Lenovo M75q" });
            await db.SaveChangesAsync();
        }
        var portables = await _service.ModelesConnusAsync(TypeMateriel.PcPortable);
        Assert.Equal(["LENOVO - V15 G4 AMN", "HP ProBook 450 G9"], portables);
        Assert.Equal(["LENOVO - V15 G4 AMN"], ServiceMouvements.FiltrerModeles(portables, "v15 g4"));
        Assert.Equal(portables, ServiceMouvements.FiltrerModeles(portables, ""));
        Assert.Empty(ServiceMouvements.FiltrerModeles(portables, "m75q"));
        Assert.Equal(["Lenovo M75q"], await _service.ModelesConnusAsync(TypeMateriel.PcFixe));
    }
}
