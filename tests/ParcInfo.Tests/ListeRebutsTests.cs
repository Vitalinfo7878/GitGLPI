using ParcInfo.Web.Domain;
using ParcInfo.Web.Services;

namespace ParcInfo.Tests;

[Collection("Chiffrement")]
public sealed class ListeRebutsTests : IDisposable
{
    private readonly BaseDeTest _fabrique = new();
    public void Dispose() => _fabrique.Dispose();

    [Fact]
    public async Task Rebuts_et_attente_avec_date_raison_fiche_et_filtres()
    {
        using (var db = _fabrique.CreateDbContext())
        {
            var region = new Region { Nom = "SUD OUEST" };
            var fiche = new Fiche { Type = TypeFiche.MiseAuRebut, Annee = 2026, Numero = 300, Code = "FIRE2026 0300", CreeLe = DateTime.UtcNow };
            var pc = new Materiel { NumInterne = "PO0100", Type = TypeMateriel.PcPortable, Modele = "Lenovo V15", Statut = StatutMateriel.Rebute, Region = region, NumImmo = "IMM-1" };
            var ecran = new Materiel { NumInterne = "E0200", Type = TypeMateriel.Ecran, Statut = StatutMateriel.Rebute };
            var attente = new Materiel { NumInterne = "I0300", Type = TypeMateriel.Imprimante, Statut = StatutMateriel.RebutEnAttente };
            var actif = new Materiel { NumInterne = "PO0400", Type = TypeMateriel.PcPortable, Statut = StatutMateriel.Attribue };
            var vole = new Materiel { NumInterne = "PC0500", Type = TypeMateriel.PcFixe, Statut = StatutMateriel.VolePerdu };
            db.AddRange(region, fiche, pc, ecran, attente, actif, vole);
            db.Mouvements.AddRange(
                new Mouvement { Numero = 1, Materiel = pc, Type = TypeMouvement.Attribution, Date = new(2024, 3, 1), DestinationLibre = "Camille" },
                new Mouvement { Numero = 2, Materiel = pc, Type = TypeMouvement.MiseAuRebut, Date = new(2026, 10, 5), Expediteur = "Camille TEST",
                    DestinationLibre = "REBUT", Commentaire = "Écran cassé", Fiche = fiche },
                // Repris de l'ancien classeur : simple sortie vers « REBUT »
                new Mouvement { Numero = 3, Materiel = ecran, Type = TypeMouvement.SortieInitiale, Date = new(2025, 6, 2), DestinationLibre = "REBUT" },
                new Mouvement { Numero = 4, Materiel = attente, Type = TypeMouvement.RebutEnAttente, Date = new(2026, 11, 20), Expediteur = "SERVICE INFORMATIQUE" },
                new Mouvement { Numero = 5, Materiel = actif, Type = TypeMouvement.Attribution, Date = new(2026, 1, 1) },
                new Mouvement { Numero = 6, Materiel = vole, Type = TypeMouvement.VolPerte, Date = new(2026, 2, 3), Expediteur = "Site 087", Commentaire = "Cambriolage" });
            await db.SaveChangesAsync();
        }

        List<MaterielRebute> tous;
        await using (var db = _fabrique.CreateDbContext()) tous = await ListeRebuts.ChargerAsync(db);
        Assert.Equal(["E0200", "I0300", "PC0500", "PO0100"], tous.Select(m => m.NumInterne).Order());

        var rebute = tous.Single(m => m.NumInterne == "PO0100");
        Assert.Equal((new DateOnly(2026, 10, 5), "Camille TEST", "Écran cassé", "FIRE2026 0300", "SUD OUEST"),
            (rebute.DateRebut, rebute.AncienDetenteur, rebute.Raison, rebute.Fiche, rebute.Region));
        Assert.Equal(new DateOnly(2025, 6, 2), tous.Single(m => m.NumInterne == "E0200").DateRebut);

        // Onglets
        Assert.Equal(["PO0100", "E0200"], new FiltreRebuts().Appliquer(tous).Select(m => m.NumInterne)); // le plus récent d'abord
        Assert.Equal(["I0300"], new FiltreRebuts { Vue = "attente" }.Appliquer(tous).Select(m => m.NumInterne));
        var perdu = Assert.Single(new FiltreRebuts { Vue = "perdus" }.Appliquer(tous));
        Assert.Equal(("PC0500", new DateOnly(2026, 2, 3), "Cambriolage"), (perdu.NumInterne, perdu.DateRebut, perdu.Raison));
        Assert.Equal(4, new FiltreRebuts { Vue = "tous" }.Appliquer(tous).Count());
        // « Ordinateurs » : PC fixes et portables
        Assert.Equal(["PC0500", "PO0100"], new FiltreRebuts { Vue = "tous", Type = FiltreTypeMateriel.Ordinateurs }.Appliquer(tous).Select(m => m.NumInterne).Order());
        Assert.True(FiltreTypeMateriel.Correspond(FiltreTypeMateriel.Ordinateurs, TypeMateriel.PcFixe));
        Assert.False(FiltreTypeMateriel.Correspond(FiltreTypeMateriel.Ordinateurs, TypeMateriel.Ecran));
        Assert.Null(FiltreTypeMateriel.Valide("Inconnu"));
        // Filtres
        Assert.Equal(["PO0100"], new FiltreRebuts { Type = nameof(TypeMateriel.PcPortable) }.Appliquer(tous).Select(m => m.NumInterne));
        Assert.Equal(["E0200"], new FiltreRebuts { Annee = 2025 }.Appliquer(tous).Select(m => m.NumInterne));
        Assert.Equal(["PO0100"], new FiltreRebuts { Region = "SUD OUEST" }.Appliquer(tous).Select(m => m.NumInterne));
        Assert.Equal(["PO0100"], new FiltreRebuts { Texte = "ecran casse" }.Appliquer(tous).Select(m => m.NumInterne));
        Assert.Equal(["PO0100"], new FiltreRebuts { Texte = "imm-1" }.Appliquer(tous).Select(m => m.NumInterne));
        Assert.Equal("vue=attente&type=Ecran&annee=2025&q=PC%20cass%C3%A9", new FiltreRebuts { Vue = "attente", Type = nameof(TypeMateriel.Ecran), Annee = 2025, Texte = "PC cassé" }.Requete());
    }
}
