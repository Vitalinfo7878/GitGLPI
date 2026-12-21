namespace ParcInfo.Web.Services;

/// <summary>
/// Liste de tickets parcourue depuis la page Tickets (onglet, catégorie et recherche en cours), pour passer de l'un à l'autre
/// avec les flèches de la page d'un ticket. Une par onglet de navigateur (circuit Blazor).
/// </summary>
public sealed class NavigationTickets
{
    public IReadOnlyList<int> Ids { get; private set; } = [];
    public string Libelle { get; private set; } = "";

    public void Definir(IEnumerable<int> ids, string libelle)
    {
        Ids = ids.ToList();
        Libelle = libelle;
    }
}
