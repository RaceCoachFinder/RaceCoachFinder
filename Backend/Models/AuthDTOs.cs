namespace Backend.Models;

public record RegistrerenVerzoek(string Naam, string Email, string Wachtwoord, string Rol, bool MarketingToestemming = false, string? Taal = null);
public record InloggenVerzoek(string Email, string Wachtwoord);
public record InloggenAntwoord(string Token, string Id, string Naam, string Email, string Rol, bool HeeftAccountIngericht, bool GratisToegang = false);
public record AccountInrichtenVerzoek(string NieuwEmail, string NieuwWachtwoord);
