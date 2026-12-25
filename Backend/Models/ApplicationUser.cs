using Microsoft.AspNetCore.Identity;

namespace Backend.Models;

public class ApplicationUser : IdentityUser
{
    public string Naam { get; set; } = string.Empty;
    public string Rol { get; set; } = "Rijder"; // Coach, Rijder, Admin
    public bool HeeftAccountIngericht { get; set; } = true; // false = code-account, moet nog email+wachtwoord instellen
    public DateTime? GratisVerlooptOp { get; set; }
    public string? MollieKlantId { get; set; }
    public bool AbonnementActief { get; set; } = false;
    public DateTime? AbonnementVerlooptOp { get; set; }
    // Rijder mag contact leggen en reageren (zie RijderToegangService); null = nog niet betaald
    public DateTime? RijderToegangOp { get; set; }
    public string? RijderToegangReden { get; set; } // "betaald", "gratis" (plek van de admin) of "bestaand" (account van vóór de invoering)
    public string? RijderToegangBetalingId { get; set; } // laatst gestarte Mollie-betaling
    public bool MarketingToestemming { get; set; } = false;
    public DateTime AangemaaktOp { get; set; } = DateTime.UtcNow;
}
