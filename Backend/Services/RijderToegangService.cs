using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Mollie.Api.Client;
using Mollie.Api.Models;
using Mollie.Api.Models.Payment;
using Mollie.Api.Models.Payment.Request;
using Mollie.Api.Models.Payment.Response;
using Backend.Data;
using Backend.Models;

namespace Backend.Services;

// Rijders: account aanmaken en rondkijken is gratis. Voor contact leggen of ergens op reageren betalen
// ze één keer €5; daarna is het onbeperkt. Wie al coach is, betaalt niets.
//
// "Al coach" = heeft ooit een coachabonnement betaald of een gratis coachperiode gekregen. Alleen
// registreren als coach telt niet, anders is de €5 te omzeilen. Een coach met een verlopen abonnement
// houdt toegang tot zijn gesprekken.
//
// De admin kan instellen dat de volgende X nieuwe rijders gratis toegang krijgen (reden "gratis"). Een plek
// wordt pas gebruikt als de rijder zijn e-mailadres heeft bevestigd.
//
// Accounts van vóór de invoering hebben bij de migratie toegang gekregen (reden "bestaand").
public class RijderToegangService
{
    public const decimal Prijs = 5.00m;
    public const string Melding =
        "Om contact te leggen of te reageren betaal je eenmalig €5. Daarna kun je onbeperkt berichten sturen en reageren.";
    public const string MeldingCoach =
        "Activeer eerst je coachabonnement om berichten te sturen en te reageren.";

    private const string BackendUrl = "https://racecoachfinder-production.up.railway.app";
    private const string FrontendUrl = "https://www.racecoachfinder.nl";
    private const string MetadataSleutel = "rijderToegang";
    public const int MaxGratisPlekken = 1000;
    private const string GratisPlekkenSleutel = "GratisRijdersOver"; // in AppInstellingen

    private readonly AppDbContext _context;
    private readonly IConfiguration _config;
    private readonly IHttpClientFactory _http;

    public RijderToegangService(AppDbContext context, IConfiguration config, IHttpClientFactory http)
    {
        _context = context;
        _config = config;
        _http = http;
    }

    private PaymentClient Client => new(
        Environment.GetEnvironmentVariable("MOLLIE_API_KEY") ?? _config["Mollie:ApiKey"]
            ?? throw new InvalidOperationException("Mollie API key niet geconfigureerd."),
        _http.CreateClient(MollieConnectService.HttpNaam));

    private static bool HeeftRol(ApplicationUser g, string rol) =>
        (g.Rol ?? "").Split(',').Any(r => r.Trim() == rol);

    public static bool IsAlCoach(ApplicationUser g) =>
        HeeftRol(g, "Coach") && (g.AbonnementVerlooptOp != null || g.GratisVerlooptOp != null);

    public static bool HeeftToegang(ApplicationUser g) =>
        g.RijderToegangOp != null || HeeftRol(g, "Admin") || IsAlCoach(g);

    // Alleen coach (geen rijder): die neemt een abonnement in plaats van de €5
    public static bool MoetAbonnementNemen(ApplicationUser g) =>
        !HeeftToegang(g) && HeeftRol(g, "Coach") && !HeeftRol(g, "Rijder");

    // null = mag contact leggen, anders de melding voor de gebruiker (hoort bij status 402)
    public async Task<string?> ControleerContactAsync(string gebruikerId)
    {
        var g = await _context.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == gebruikerId);
        if (g == null || HeeftToegang(g)) return null;
        return MoetAbonnementNemen(g) ? MeldingCoach : Melding;
    }

    // Hoeveel nieuwe rijders er nog gratis toegang krijgen
    public async Task<int> GratisPlekkenAsync()
    {
        var waarde = await _context.AppInstellingen.Where(i => i.Sleutel == GratisPlekkenSleutel)
            .Select(i => i.Waarde).FirstOrDefaultAsync();
        return int.TryParse(waarde, out var aantal) ? aantal : 0;
    }

    public async Task ZetGratisPlekkenAsync(int aantal)
    {
        var waarde = aantal.ToString();
        var bijgewerkt = await _context.AppInstellingen.Where(i => i.Sleutel == GratisPlekkenSleutel)
            .ExecuteUpdateAsync(s => s.SetProperty(i => i.Waarde, waarde));
        if (bijgewerkt > 0) return;
        _context.AppInstellingen.Add(new AppInstelling { Sleutel = GratisPlekkenSleutel, Waarde = waarde });
        await _context.SaveChangesAsync();
    }

    // Nieuwe rijder: geeft gratis toegang als er nog een plek over is. true = gratis gekregen.
    // Aftellen gebeurt in één query, zodat twee rijders tegelijk nooit dezelfde plek krijgen.
    public async Task<bool> GeefGratisPlekAsync(ApplicationUser g)
    {
        if (!HeeftRol(g, "Rijder") || HeeftToegang(g)) return false;

        await using var transactie = await _context.Database.BeginTransactionAsync();
        var plek = await _context.Database.ExecuteSqlAsync(
            $"UPDATE AppInstellingen SET Waarde = CAST(Waarde AS INTEGER) - 1 WHERE Sleutel = {GratisPlekkenSleutel} AND CAST(Waarde AS INTEGER) > 0");
        if (plek == 0) return false;
        var gegeven = await _context.Users.Where(u => u.Id == g.Id && u.RijderToegangOp == null)
            .ExecuteUpdateAsync(s => s
                .SetProperty(u => u.RijderToegangOp, DateTime.UtcNow)
                .SetProperty(u => u.RijderToegangReden, "gratis"));
        if (gegeven == 0) return false; // had al toegang: transactie wordt teruggedraaid
        await transactie.CommitAsync();
        return true;
    }

    // Start de betaling van €5; geeft de betaalpagina van Mollie terug, of null als de rijder al betaald heeft
    public async Task<string?> StartAsync(ApplicationUser g, string? terug)
    {
        // Al een betaling gestart? Dan die gebruiken (voorkomt dubbel betalen)
        if (!string.IsNullOrEmpty(g.RijderToegangBetalingId))
        {
            PaymentResponse? bestaande = null;
            try { bestaande = await Client.GetPaymentAsync(g.RijderToegangBetalingId); }
            catch (MollieApiException ex) when (ex.Details?.Status is 404 or 410) { }
            if (bestaande != null)
            {
                if (await VerwerkAsync(bestaande)) return null;
                if (bestaande.Status == PaymentStatus.Open && bestaande.Links.Checkout?.Href is { } href) return href;
            }
        }

        var redirect = $"{FrontendUrl}/betaling-succes.html?toegang=1";
        if (IsEigenPagina(terug)) redirect += "&terug=" + Uri.EscapeDataString(terug!);

        var betaling = await Client.CreatePaymentAsync(new PaymentRequest
        {
            Amount = new Amount(Currency.EUR, MollieConnectService.Bedrag(Prijs)),
            Description = "RaceCoachFinder – eenmalige bijdrage rijder",
            RedirectUrl = redirect,
            WebhookUrl = $"{BackendUrl}/api/betaling/webhook-toegang",
            Metadata = JsonSerializer.Serialize(new Dictionary<string, string> { [MetadataSleutel] = g.Id })
        });
        await _context.Users.Where(u => u.Id == g.Id)
            .ExecuteUpdateAsync(s => s.SetProperty(u => u.RijderToegangBetalingId, betaling.Id));
        return betaling.Links.Checkout?.Href ?? throw new InvalidOperationException("Mollie gaf geen betaalpagina terug.");
    }

    // Status van de laatst gestarte betaling; is die betaald, dan krijgt de rijder meteen toegang
    public async Task<string> StatusAsync(ApplicationUser g)
    {
        if (g.RijderToegangOp != null) return PaymentStatus.Paid;
        if (string.IsNullOrEmpty(g.RijderToegangBetalingId)) return "onbekend";
        var betaling = await Client.GetPaymentAsync(g.RijderToegangBetalingId);
        await VerwerkAsync(betaling);
        return betaling.Status ?? "onbekend";
    }

    public async Task VerwerkWebhookAsync(string betalingId)
    {
        try { await VerwerkAsync(await Client.GetPaymentAsync(betalingId)); }
        catch (MollieApiException ex) when (ex.Details?.Status is 400 or 404 or 410) { } // onbekend id
    }

    // Geeft toegang als dit een betaalde bijdrage is. Mag vaker worden aangeroepen voor dezelfde betaling.
    private async Task<bool> VerwerkAsync(PaymentResponse betaling)
    {
        if (betaling.Status != PaymentStatus.Paid || GebruikerUit(betaling.Metadata) is not { } id) return false;
        await _context.Users.Where(u => u.Id == id && u.RijderToegangOp == null)
            .ExecuteUpdateAsync(s => s
                .SetProperty(u => u.RijderToegangOp, DateTime.UtcNow)
                .SetProperty(u => u.RijderToegangReden, "betaald")
                .SetProperty(u => u.RijderToegangBetalingId, betaling.Id));
        return true;
    }

    private static string? GebruikerUit(string? metadata)
    {
        if (string.IsNullOrEmpty(metadata)) return null;
        try
        {
            using var doc = JsonDocument.Parse(metadata);
            return doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty(MetadataSleutel, out var id) ? id.GetString() : null;
        }
        catch (JsonException) { return null; }
    }

    // Alleen een pagina binnen de eigen site als terug-adres (zelfde regel als terugAdres() in auth.js)
    private static bool IsEigenPagina(string? terug) =>
        terug is { Length: < 500 } && Regex.IsMatch(terug, @"\A[a-z0-9-]+\.html(\?[^#\s]*)?\z", RegexOptions.IgnoreCase);
}
