namespace ParcInfo.Web.Services;

/// <summary>
/// Liste de rapatriements parcourue depuis la page Rapatriements (onglet et recherche en cours), pour passer de l'un à l'autre
/// avec les flèches de la page d'un rapatriement. Une par onglet de navigateur (circuit Blazor).
/// </summary>
public sealed class NavigationRapatriements
{
    public IReadOnlyList<int> Ids { get; private set; } = [];
    public string Libelle { get; private set; } = "";

    public void Definir(IEnumerable<int> ids, string libelle)
    {
        Ids = ids.ToList();
        Libelle = libelle;
    }
}
