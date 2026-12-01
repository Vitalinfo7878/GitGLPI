using Microsoft.EntityFrameworkCore;
using ParcInfo.Web.Data;
using ParcInfo.Web.Domain;
using ParcInfo.Web.Import;

namespace ParcInfo.Web.Services;

/// <summary>Filtre « Type » des listes de matériel : un type, ou « Ordinateurs » (PC fixes et portables).</summary>
public static class FiltreTypeMateriel
{
    public const string Ordinateurs = "Ordinateurs";

    public static bool Correspond(string? filtre, TypeMateriel type) => string.IsNullOrEmpty(filtre)
        || (filtre == Ordinateurs ? type is TypeMateriel.PcFixe or TypeMateriel.PcPortable : filtre == type.ToString());

    public static string? Valide(string? filtre) =>
        filtre == Ordinateurs || Enum.TryParse<TypeMateriel>(filtre, out _) ? filtre : null;
}

/// <summary>Matériel sorti du parc : rebuté, en attente de rebut, volé ou perdu, avec les informations de sa sortie.</summary>
public sealed record MaterielRebute(
    int Id, string NumInterne, TypeMateriel Type, string? Modele, string? NumSerie, StatutMateriel Statut, int? Annee,
    DateOnly? DateRebut, int? NumeroMouvement, int? FicheId, string? Fiche, string? AncienDetenteur, string? Raison, string? Region,
    string? NumImmo, string? NumFacture)
{
    /// <summary>Texte de recherche, sans accents ni majuscules.</summary>
    public string Recherche { get; } = Normalisation.SansAccents(
        $"{NumInterne} {Type.Libelle()} {Modele} {NumSerie} {AncienDetenteur} {Raison} {Region} {Fiche} {NumImmo} {NumFacture} {NumeroMouvement}").ToLowerInvariant();
}

/// <summary>Filtres de la page « Matériel rebuté », repris tels quels par l'export Excel.</summary>
public sealed class FiltreRebuts
{
    /// <summary>« rebutes », « attente », « perdus » ou « tous ».</summary>
    public string Vue { get; set; } = "rebutes";
    /// <summary>Type de matériel (nom), ou « Ordinateurs ».</summary>
    public string? Type { get; set; }
    public int? Annee { get; set; }
    public string? Region { get; set; }
    public string? Texte { get; set; }

    public static bool EstRebute(MaterielRebute m) => m.Statut == StatutMateriel.Rebute;

    public IEnumerable<MaterielRebute> Appliquer(IEnumerable<MaterielRebute> liste, bool ignorerVue = false)
    {
        var q = liste;
        if (!ignorerVue)
            q = Vue switch
            {
                "attente" => q.Where(m => m.Statut == StatutMateriel.RebutEnAttente),
                "perdus" => q.Where(m => m.Statut == StatutMateriel.VolePerdu),
                "tous" => q,
                _ => q.Where(EstRebute),
            };
        if (!string.IsNullOrEmpty(Type)) q = q.Where(m => FiltreTypeMateriel.Correspond(Type, m.Type));
        if (Annee is { } a) q = q.Where(m => m.DateRebut?.Year == a);
        if (!string.IsNullOrWhiteSpace(Region)) q = q.Where(m => m.Region == Region);
        if (!string.IsNullOrWhiteSpace(Texte))
        {
            var mots = Normalisation.SansAccents(Texte).ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries);
            q = q.Where(m => mots.All(m.Recherche.Contains));
        }
        return q.OrderByDescending(m => m.DateRebut ?? DateOnly.MinValue).ThenBy(m => m.NumInterne);
    }

    /// <summary>Paramètres d'adresse de l'export Excel.</summary>
    public string Requete()
    {
        var p = new List<string> { $"vue={Uri.EscapeDataString(Vue)}" };
        if (!string.IsNullOrEmpty(Type)) p.Add($"type={Uri.EscapeDataString(Type)}");
        if (Annee is { } a) p.Add($"annee={a}");
        if (!string.IsNullOrWhiteSpace(Region)) p.Add($"region={Uri.EscapeDataString(Region)}");
        if (!string.IsNullOrWhiteSpace(Texte)) p.Add($"q={Uri.EscapeDataString(Texte)}");
        return string.Join('&', p);
    }
}

public static class ListeRebuts
{
    private static readonly TypeMouvement[] TypesSortie = [TypeMouvement.MiseAuRebut, TypeMouvement.RebutEnAttente, TypeMouvement.VolPerte];
    private static readonly StatutMateriel[] Statuts = [StatutMateriel.Rebute, StatutMateriel.RebutEnAttente, StatutMateriel.VolePerdu];

    /// <summary>
    /// Matériel rebuté, en attente de rebut, volé ou perdu. Sortie = dernier mouvement « Mise au rebut », « Mise en attente de rebut » ou « Vol / perte »,
    /// à défaut (matériel repris de l'ancien classeur) le dernier mouvement vers « REBUT », sinon le dernier mouvement.
    /// </summary>
    public static async Task<List<MaterielRebute>> ChargerAsync(ParcDbContext db, CancellationToken ct = default)
    {
        var materiels = await db.Materiels.AsNoTracking()
            .Include(m => m.Region).Include(m => m.Mouvements).ThenInclude(x => x.Fiche)
            .Where(m => Statuts.Contains(m.Statut))
            .ToListAsync(ct);
        return materiels.Select(m =>
        {
            var ordre = m.Mouvements.OrderByDescending(x => x.Date ?? DateOnly.MinValue).ThenByDescending(x => x.Numero).ToList();
            var mv = ordre.FirstOrDefault(x => TypesSortie.Contains(x.Type))
                ?? ordre.FirstOrDefault(x => string.Equals(x.DestinationLibre, "REBUT", StringComparison.OrdinalIgnoreCase))
                ?? ordre.FirstOrDefault();
            var expediteur = mv?.Expediteur;
            return new MaterielRebute(m.Id, m.NumInterne, m.Type, m.Modele, m.NumSerie, m.Statut, m.AnneeAcquisition,
                mv?.Date ?? (mv is null ? DateOnly.FromDateTime(m.ModifieLe) : null), mv?.Numero, mv?.FicheId, mv?.Fiche?.Code,
                string.IsNullOrWhiteSpace(expediteur) ? null : expediteur, mv?.Commentaire, m.Region?.Nom ?? mv?.Region, m.NumImmo, m.NumFacture);
        }).ToList();
    }
}
