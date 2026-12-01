using Microsoft.EntityFrameworkCore;
using ParcInfo.Web.Data;
using ParcInfo.Web.Domain;
using ParcInfo.Web.Import;

namespace ParcInfo.Web.Services;

/// <summary>Matériel rebuté ou en attente de rebut, avec les informations de sa mise au rebut.</summary>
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
    /// <summary>« rebutes », « attente » ou « tous ».</summary>
    public string Vue { get; set; } = "rebutes";
    public TypeMateriel? Type { get; set; }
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
                "tous" => q,
                _ => q.Where(EstRebute),
            };
        if (Type is { } t) q = q.Where(m => m.Type == t);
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
        if (Type is { } t) p.Add($"type={t}");
        if (Annee is { } a) p.Add($"annee={a}");
        if (!string.IsNullOrWhiteSpace(Region)) p.Add($"region={Uri.EscapeDataString(Region)}");
        if (!string.IsNullOrWhiteSpace(Texte)) p.Add($"q={Uri.EscapeDataString(Texte)}");
        return string.Join('&', p);
    }
}

public static class ListeRebuts
{
    private static readonly TypeMouvement[] TypesRebut = [TypeMouvement.MiseAuRebut, TypeMouvement.RebutEnAttente];

    /// <summary>
    /// Matériel rebuté ou en attente de rebut. Mise au rebut = dernier mouvement « Mise au rebut » ou « Mise en attente de rebut »,
    /// à défaut (matériel repris de l'ancien classeur) le dernier mouvement vers « REBUT », sinon le dernier mouvement.
    /// </summary>
    public static async Task<List<MaterielRebute>> ChargerAsync(ParcDbContext db, CancellationToken ct = default)
    {
        var materiels = await db.Materiels.AsNoTracking()
            .Include(m => m.Region).Include(m => m.Mouvements).ThenInclude(x => x.Fiche)
            .Where(m => m.Statut == StatutMateriel.Rebute || m.Statut == StatutMateriel.RebutEnAttente)
            .ToListAsync(ct);
        return materiels.Select(m =>
        {
            var ordre = m.Mouvements.OrderByDescending(x => x.Date ?? DateOnly.MinValue).ThenByDescending(x => x.Numero).ToList();
            var mv = ordre.FirstOrDefault(x => TypesRebut.Contains(x.Type))
                ?? ordre.FirstOrDefault(x => string.Equals(x.DestinationLibre, "REBUT", StringComparison.OrdinalIgnoreCase))
                ?? ordre.FirstOrDefault();
            var expediteur = mv?.Expediteur;
            return new MaterielRebute(m.Id, m.NumInterne, m.Type, m.Modele, m.NumSerie, m.Statut, m.AnneeAcquisition,
                mv?.Date ?? (mv is null ? DateOnly.FromDateTime(m.ModifieLe) : null), mv?.Numero, mv?.FicheId, mv?.Fiche?.Code,
                string.IsNullOrWhiteSpace(expediteur) ? null : expediteur, mv?.Commentaire, m.Region?.Nom ?? mv?.Region, m.NumImmo, m.NumFacture);
        }).ToList();
    }
}
