namespace ParcInfo.Web.Services;

/// <summary>
/// Liste de demandes parcourue depuis la page Demandes (onglet et recherche en cours), pour passer d'une demande à l'autre
/// avec les flèches de la page d'une demande. Une par onglet de navigateur (circuit Blazor).
/// </summary>
public sealed class NavigationDemandes
{
    public IReadOnlyList<Guid> Ids { get; private set; } = [];
    /// <summary>Nom de la liste affiché avec le compteur (« À traiter », « Terminées »…).</summary>
    public string Libelle { get; private set; } = "";

    public void Definir(IEnumerable<Guid> ids, string libelle)
    {
        Ids = ids.ToList();
        Libelle = libelle;
    }
}
