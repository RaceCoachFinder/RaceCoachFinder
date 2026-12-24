using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Backend.Data;
using Backend.Models;
using Backend.Services;
using Mollie.Api.Client;
using Mollie.Api.Models;
using Mollie.Api.Models.Customer;
using Mollie.Api.Models.Payment;
using Mollie.Api.Models.Payment.Request;
using Mollie.Api.Models.Payment.Response;
using Mollie.Api.Models.Subscription;
using System.Security.Claims;

namespace Backend.Controllers;

[ApiController]
[Route("api/[controller]")]
public class BetalingController : ControllerBase
{
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly IConfiguration _config;
    private readonly AppDbContext _context;
    private readonly IEmailService _email;

    public BetalingController(UserManager<ApplicationUser> userManager, IConfiguration config, AppDbContext context, IEmailService email)
    {
        _userManager = userManager;
        _config = config;
        _context = context;
        _email = email;
    }

    // Factuur is betaald: coach een mail sturen (instelling 'Betaalverzoek updates')
    private async Task MeldFactuurBetaald(Boeking boeking)
    {
        try
        {
            var coach = await _userManager.FindByIdAsync(boeking.CoachGebruikerId);
            if (coach == null || string.IsNullOrEmpty(coach.Email) || !coach.Email.Contains('@')) return;
            var inst = await _context.GebruikerInstellingen.FirstOrDefaultAsync(i => i.GebruikerId == coach.Id);
            if (!(inst?.EmailAan ?? true) || !(inst?.EmailBijBetaalUpdate ?? true)) return;
            var rijderNaam = (await _userManager.FindByIdAsync(boeking.RijderGebruikerId))?.Naam ?? "De rijder";
            var factuurnummer = boeking.FactuurnummerTekst ?? $"F-{boeking.AangemaaktOp:yyyy}-{boeking.Id:D4}";
            var taal = inst?.EmailTaal == "en" ? "en" : "nl";
            await _email.VerstuurAsync(coach.Email, coach.Naam, EmailTemplates.FactuurBetaaldOnderwerp(factuurnummer, taal),
                EmailTemplates.FactuurBetaald(coach.Naam, rijderNaam, factuurnummer, boeking.Omschrijving, boeking.Bedrag,
                    $"{FrontendUrl}/berichten.html?partner={Uri.EscapeDataString(boeking.RijderGebruikerId)}", taal));
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("Mail factuur betaald mislukt: " + ex.Message);
        }
    }

    private string ApiKey =>
        Environment.GetEnvironmentVariable("MOLLIE_API_KEY")
        ?? _config["Mollie:ApiKey"]
        ?? throw new InvalidOperationException("Mollie API key niet geconfigureerd.");

    private const string BackendUrl = "https://racecoachfinder-production.up.railway.app";
    private const string FrontendUrl = "https://www.racecoachfinder.nl";

    [HttpPost("start-abonnement")]
    [Authorize(Roles = "Coach")]
    public async Task<IActionResult> StartAbonnement()
    {
        try
        {
            var gebruiker = await _userManager.GetUserAsync(User);
            if (gebruiker == null) return Unauthorized();
            var nu = DateTime.UtcNow;
            if (gebruiker.AbonnementActief && gebruiker.AbonnementVerlooptOp > nu)
                return BadRequest("Je hebt al een actief abonnement.");
            if (gebruiker.GratisVerlooptOp.HasValue && gebruiker.GratisVerlooptOp.Value.Year >= 9999)
                return BadRequest("Je account is voor altijd gratis; je hebt geen abonnement nodig.");

            // Tijdens de gratis periode: alleen €0,01 om de rekening te koppelen,
            // het abonnement van €10/maand start op de einddatum van de gratis periode.
            DateTime? startOp = gebruiker.GratisVerlooptOp.HasValue && gebruiker.GratisVerlooptOp > nu
                ? gebruiker.GratisVerlooptOp.Value.Date
                : null;

            var klantClient = new CustomerClient(ApiKey);
            var betalingClient = new PaymentClient(ApiKey);

            // Een klant uit de testmodus bestaat niet bij een live-sleutel (en andersom): dan een nieuwe aanmaken
            if (!string.IsNullOrEmpty(gebruiker.MollieKlantId))
            {
                try
                {
                    var bestaand = await klantClient.GetCustomerAsync(gebruiker.MollieKlantId);
                    if (bestaand.Mode != (ApiKey.StartsWith("live_") ? Mode.Live : Mode.Test))
                        gebruiker.MollieKlantId = null;
                }
                catch (MollieApiException ex) when (ex.Details?.Status is 404 or 410 or 422)
                {
                    gebruiker.MollieKlantId = null;
                }
            }

            if (string.IsNullOrEmpty(gebruiker.MollieKlantId))
            {
                var email = gebruiker.Email;
                var geldigEmail = !string.IsNullOrEmpty(email) && email.Contains('@') && email.IndexOf('.', email.IndexOf('@')) > 0;
                var klant = await klantClient.CreateCustomerAsync(new CustomerRequest
                {
                    Name = gebruiker.Naam,
                    Email = geldigEmail ? email : null
                });
                gebruiker.MollieKlantId = klant.Id;
                await _userManager.UpdateAsync(gebruiker);
            }

            var betaling = await betalingClient.CreatePaymentAsync(new PaymentRequest
            {
                Amount = new Amount(Currency.EUR, startOp.HasValue ? "0.01" : "5.00"),
                Description = startOp.HasValue
                    ? $"RaceCoachFinder – rekening koppelen, abonnement start {startOp:dd-MM-yyyy}"
                    : "RaceCoachFinder – eerste maand introductieprijs (daarna €10/mnd)",
                RedirectUrl = startOp.HasValue
                    ? $"{FrontendUrl}/betaling-succes.html?start={startOp:yyyy-MM-dd}"
                    : $"{FrontendUrl}/betaling-succes.html",
                WebhookUrl = $"{BackendUrl}/api/betaling/webhook",
                SequenceType = SequenceType.First,
                CustomerId = gebruiker.MollieKlantId,
                Metadata = startOp.HasValue ? $"{{\"startOp\":\"{startOp:yyyy-MM-dd}\"}}" : null
            });

            return Ok(new { checkoutUrl = betaling.Links.Checkout?.Href });
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("StartAbonnement fout: " + ex.ToString());
            return StatusCode(500, "Het abonnement kon niet gestart worden. Probeer het later opnieuw of neem contact met ons op.");
        }
    }

    [HttpGet("status")]
    [Authorize(Roles = "Coach")]
    public async Task<IActionResult> GetStatus()
    {
        var gebruiker = await _userManager.GetUserAsync(User);
        if (gebruiker == null) return Unauthorized();

        var nu = DateTime.UtcNow;
        return Ok(new
        {
            abonnementActief = gebruiker.AbonnementActief && gebruiker.AbonnementVerlooptOp > nu,
            inGratisperiode = gebruiker.GratisVerlooptOp.HasValue && gebruiker.GratisVerlooptOp > nu,
            gratisVerlooptOp = gebruiker.GratisVerlooptOp,
            abonnementVerlooptOp = gebruiker.AbonnementVerlooptOp
        });
    }

    // Details voor 'Abonnement beheren': lokale status + lopend Mollie-abonnement
    [HttpGet("abonnement")]
    [Authorize(Roles = "Coach")]
    public async Task<IActionResult> GetAbonnement()
    {
        var gebruiker = await _userManager.GetUserAsync(User);
        if (gebruiker == null) return Unauthorized();

        var nu = DateTime.UtcNow;
        object? mollie = null;
        var mollieFout = false;
        if (!string.IsNullOrEmpty(gebruiker.MollieKlantId))
        {
            try
            {
                var lijst = await new SubscriptionClient(ApiKey).GetSubscriptionListAsync(gebruiker.MollieKlantId, null, 50);
                var lopend = lijst.Items.FirstOrDefault(a => a.Status == SubscriptionStatus.Active || a.Status == SubscriptionStatus.Pending);
                if (lopend != null)
                    mollie = new { status = lopend.Status, volgendeBetaling = lopend.NextPaymentDate, bedrag = lopend.Amount?.Value };
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("GetAbonnement Mollie fout: " + ex.Message);
                mollieFout = true;
            }
        }

        return Ok(new
        {
            abonnementActief = gebruiker.AbonnementActief && gebruiker.AbonnementVerlooptOp > nu,
            abonnementVerlooptOp = gebruiker.AbonnementVerlooptOp,
            inGratisperiode = gebruiker.GratisVerlooptOp.HasValue && gebruiker.GratisVerlooptOp > nu,
            gratisVerlooptOp = gebruiker.GratisVerlooptOp,
            lopendAbonnement = mollie,
            mollieFout
        });
    }

    // Abonnement opzeggen: stopt toekomstige afschrijvingen bij Mollie.
    // De al betaalde periode blijft geldig tot AbonnementVerlooptOp.
    [HttpPost("stop-abonnement")]
    [Authorize(Roles = "Coach")]
    public async Task<IActionResult> StopAbonnement()
    {
        var gebruiker = await _userManager.GetUserAsync(User);
        if (gebruiker == null) return Unauthorized();
        if (string.IsNullOrEmpty(gebruiker.MollieKlantId))
            return BadRequest("Er is geen abonnement om op te zeggen.");

        try
        {
            var client = new SubscriptionClient(ApiKey);
            var lijst = await client.GetSubscriptionListAsync(gebruiker.MollieKlantId, null, 50);
            var lopend = lijst.Items
                .Where(a => a.Status == SubscriptionStatus.Active || a.Status == SubscriptionStatus.Pending)
                .ToList();
            if (lopend.Count == 0)
                return BadRequest("Er is geen lopend abonnement om op te zeggen.");

            foreach (var a in lopend)
                await client.CancelSubscriptionAsync(gebruiker.MollieKlantId, a.Id);

            // Opgezegd vóór de eerste €10: er is niets betaald, dus geen abonnementsperiode
            if (gebruiker.GratisVerlooptOp.HasValue && gebruiker.GratisVerlooptOp > DateTime.UtcNow)
            {
                gebruiker.AbonnementActief = false;
                gebruiker.AbonnementVerlooptOp = null;
                await _userManager.UpdateAsync(gebruiker);
            }

            return Ok(new { geldigTot = gebruiker.AbonnementVerlooptOp });
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("StopAbonnement fout: " + ex);
            return StatusCode(500, "Opzeggen is niet gelukt. Probeer het later opnieuw of neem contact op.");
        }
    }

    // Alleen voor testen door een admin; coaches mogen zichzelf geen gratis abonnement geven
    [HttpPost("test-activeer")]
    [Authorize(Roles = "Admin")]
    public async Task<IActionResult> TestActiveer()
    {
        var gebruiker = await _userManager.GetUserAsync(User);
        if (gebruiker == null) return Unauthorized();
        gebruiker.AbonnementActief = true;
        gebruiker.AbonnementVerlooptOp = DateTime.UtcNow.AddMonths(1);
        await _userManager.UpdateAsync(gebruiker);
        return Ok(new { bericht = "Testabonnement geactiveerd." });
    }

    // Voor de bedankpagina: echte status van de laatste abonnementsbetaling (eerste betaling)
    [HttpGet("controle-abonnement")]
    [Authorize(Roles = "Coach")]
    public async Task<IActionResult> ControleAbonnement()
    {
        var gebruiker = await _userManager.GetUserAsync(User);
        if (gebruiker == null) return Unauthorized();
        if (string.IsNullOrEmpty(gebruiker.MollieKlantId)) return Ok(new { status = "onbekend" });
        try
        {
            var lijst = await new CustomerClient(ApiKey).GetCustomerPaymentListAsync(gebruiker.MollieKlantId, null, 10);
            var laatste = lijst.Items
                .Where(b => b.SequenceType == SequenceType.First)
                .OrderByDescending(b => b.CreatedAt)
                .FirstOrDefault();
            return Ok(new { status = laatste?.Status ?? "onbekend" });
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("ControleAbonnement fout: " + ex.Message);
            return Ok(new { status = "onbekend" });
        }
    }

    // Voor de bedankpagina: echte status van de betaling van een factuur
    [HttpGet("controle-factuur/{boekingId:int}")]
    [Authorize(Roles = "Rijder")]
    public async Task<IActionResult> ControleFactuur(int boekingId, [FromServices] MollieConnectService connect)
    {
        var rijderId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        var boeking = await _context.Boekingen.FindAsync(boekingId);
        if (boeking == null) return NotFound();
        if (boeking.RijderGebruikerId != rijderId) return Forbid();
        if (boeking.Status == "Betaald" || boeking.Status == "Voldaan") return Ok(new { status = PaymentStatus.Paid });
        if (string.IsNullOrEmpty(boeking.MollieBetalingId)) return Ok(new { status = "onbekend" });
        try
        {
            var betaling = await HaalFactuurBetalingAsync(boeking, connect);
            if (betaling == null) return Ok(new { status = "onbekend" });
            // Zelfde als de webhook: betaald = factuur op betaald (webhook kan later komen)
            if (betaling.Status == PaymentStatus.Paid && boeking.Status == "Openstaand")
            {
                boeking.Status = "Betaald";
                await _context.SaveChangesAsync();
                await MeldFactuurBetaald(boeking);
            }
            return Ok(new { status = betaling.Status });
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("ControleFactuur fout: " + ex.Message);
            return Ok(new { status = "onbekend" });
        }
    }

    [HttpPost("start-factuur/{boekingId:int}")]
    [Authorize(Roles = "Rijder")]
    public async Task<IActionResult> StartFactuur(int boekingId, [FromServices] MollieConnectService connect)
    {
        try
        {
            var rijderId = User.FindFirstValue(ClaimTypes.NameIdentifier);
            var boeking = await _context.Boekingen.FindAsync(boekingId);
            if (boeking == null) return NotFound("Boeking niet gevonden.");
            if (boeking.RijderGebruikerId != rijderId) return Forbid();
            if (boeking.Status == "Betaald" || boeking.Status == "Voldaan") return BadRequest("Deze factuur is al betaald.");
            if (boeking.Status != "Openstaand") return BadRequest("Deze factuur staat niet meer open.");
            if (boeking.BetaalWijze == BetaalKeuze.Overmaken) return BadRequest("Deze factuur betaal je via overmaken naar de coach.");
            if (boeking.Bedrag < 1) return BadRequest("Dit bedrag is te laag om online te betalen.");

            // Al een betaling gestart? Dan die gebruiken (voorkomt dubbel betalen)
            if (!string.IsNullOrEmpty(boeking.MollieBetalingId))
            {
                try
                {
                    var bestaande = await HaalFactuurBetalingAsync(boeking, connect);
                    if (bestaande?.Status == PaymentStatus.Paid)
                    {
                        boeking.Status = "Betaald";
                        await _context.SaveChangesAsync();
                        await MeldFactuurBetaald(boeking);
                        return BadRequest("Deze factuur is al betaald.");
                    }
                    // Alleen een nog openstaande betaling bij de coach hergebruiken, geen oude via RaceCoachFinder
                    if (bestaande?.Status == PaymentStatus.Open && boeking.MollieModus != null && bestaande.Links.Checkout?.Href is { } href)
                        return Ok(new { checkoutUrl = href });
                }
                catch (Exception ex) { Console.Error.WriteLine("Bestaande betaling ophalen mislukt: " + ex.Message); }
            }

            // Het geld gaat rechtstreeks naar het Mollie-account van de coach; de servicekosten naar RaceCoachFinder
            var status = await connect.StatusVoorAsync(boeking.CoachGebruikerId);
            if (status != KoppelStatus.Klaar) return StatusCode(409, MollieConnectService.MeldingVoorRijder(status));

            var servicekosten = MollieConnectService.Servicekosten(boeking.Bedrag);
            var totaal = boeking.Bedrag + servicekosten;
            var factuurnummer = boeking.FactuurnummerTekst ?? $"F-{boeking.AangemaaktOp:yyyy}-{boeking.Id:D4}";

            var betaling = await connect.MaakBetalingAsync(boeking.CoachGebruikerId, new PaymentRequest
            {
                Amount = new Amount(Currency.EUR, MollieConnectService.Bedrag(totaal)),
                Description = $"Factuur {factuurnummer} – {boeking.Omschrijving}",
                RedirectUrl = $"{FrontendUrl}/betaling-succes.html?boekingId={boekingId}",
                WebhookUrl = $"{BackendUrl}/api/betaling/webhook-factuur",
            }, servicekosten, $"Servicekosten RaceCoachFinder – factuur {factuurnummer}");

            boeking.MollieBetalingId = betaling.Id;
            boeking.MollieModus = MollieConnectService.Testmodus ? "koppeling-test" : "koppeling";
            boeking.Servicekosten = servicekosten;
            await _context.SaveChangesAsync();

            return Ok(new { checkoutUrl = betaling.Links.Checkout?.Href });
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("StartFactuur fout: " + ex.ToString());
            return StatusCode(500, "Betalen lukt op dit moment niet. Probeer het later opnieuw of neem contact met ons op.");
        }
    }

    // Betaling van een factuur ophalen: bij de coach (Mollie Connect) of, bij oude facturen, bij RaceCoachFinder
    private async Task<PaymentResponse?> HaalFactuurBetalingAsync(Boeking boeking, MollieConnectService connect)
    {
        if (string.IsNullOrEmpty(boeking.MollieBetalingId)) return null;
        if (boeking.MollieModus?.StartsWith("koppeling") == true)
            return await connect.HaalBetalingAsync(boeking.CoachGebruikerId, boeking.MollieBetalingId, boeking.MollieModus == "koppeling-test");
        return await new PaymentClient(ApiKey).GetPaymentAsync(boeking.MollieBetalingId);
    }

    [HttpPost("webhook-factuur")]
    [AllowAnonymous]
    public async Task<IActionResult> WebhookFactuur([FromForm] string id, [FromServices] MollieConnectService connect)
    {
        try
        {
            var boeking = await _context.Boekingen.FirstOrDefaultAsync(b => b.MollieBetalingId == id);
            // Onbekend, of al verwerkt (Mollie roept de webhook soms vaker aan): niets doen, ook geen tweede mail
            if (boeking == null || boeking.Status == "Betaald" || boeking.Status == "Voldaan") return Ok();

            // Status altijd zelf bij Mollie opvragen; de webhook zelf bevat alleen het id
            var betaling = await HaalFactuurBetalingAsync(boeking, connect);
            if (betaling?.Status != PaymentStatus.Paid) return Ok();

            boeking.Status = "Betaald";
            await _context.SaveChangesAsync();
            await MeldFactuurBetaald(boeking);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("WebhookFactuur fout: " + ex.Message);
        }
        return Ok();
    }

    // Rijder: mag ik contact leggen, en zo niet, wat moet ik doen?
    [HttpGet("rijder-toegang")]
    [Authorize]
    public async Task<IActionResult> RijderToegang()
    {
        var gebruiker = await _userManager.GetUserAsync(User);
        if (gebruiker == null) return Unauthorized();
        return Ok(new
        {
            heeftToegang = RijderToegangService.HeeftToegang(gebruiker),
            moetAbonnementNemen = RijderToegangService.MoetAbonnementNemen(gebruiker),
            prijs = RijderToegangService.Prijs
        });
    }

    // Rijder: eenmalig €5 betalen om contact te kunnen leggen
    [HttpPost("start-rijder-toegang")]
    [Authorize(Roles = "Rijder")]
    public async Task<IActionResult> StartRijderToegang([FromBody] RijderToegangVerzoek verzoek, [FromServices] RijderToegangService toegang)
    {
        var gebruiker = await _userManager.GetUserAsync(User);
        if (gebruiker == null) return Unauthorized();
        if (RijderToegangService.HeeftToegang(gebruiker)) return Ok(new { heeftToegang = true });
        try
        {
            var checkoutUrl = await toegang.StartAsync(gebruiker, verzoek.Terug);
            return Ok(new { heeftToegang = checkoutUrl == null, checkoutUrl });
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("StartRijderToegang fout: " + ex);
            return StatusCode(500, "Betalen lukt op dit moment niet. Probeer het later opnieuw of neem contact met ons op.");
        }
    }

    // Voor de bedankpagina: echte status van de eenmalige bijdrage
    [HttpGet("controle-rijder-toegang")]
    [Authorize]
    public async Task<IActionResult> ControleRijderToegang([FromServices] RijderToegangService toegang)
    {
        var gebruiker = await _userManager.GetUserAsync(User);
        if (gebruiker == null) return Unauthorized();
        try { return Ok(new { status = await toegang.StatusAsync(gebruiker) }); }
        catch (Exception ex)
        {
            Console.Error.WriteLine("ControleRijderToegang fout: " + ex.Message);
            return Ok(new { status = "onbekend" });
        }
    }

    [HttpPost("webhook-toegang")]
    [AllowAnonymous]
    public async Task<IActionResult> WebhookToegang([FromForm] string id, [FromServices] RijderToegangService toegang)
    {
        try
        {
            await toegang.VerwerkWebhookAsync(id);
            return Ok();
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("WebhookToegang fout: " + ex.Message);
            return StatusCode(500); // Mollie probeert het dan later opnieuw
        }
    }

    [HttpPost("webhook")]
    [AllowAnonymous]
    public async Task<IActionResult> Webhook([FromForm] string id)
    {
        try
        {
            var betalingClient = new PaymentClient(ApiKey);
            var betaling = await betalingClient.GetPaymentAsync(id);

            if (betaling.Status?.ToString().ToLower() != "paid") return Ok();
            // Geen klant = geen abonnementsbetaling (bijv. de eenmalige bijdrage van een rijder)
            if (string.IsNullOrEmpty(betaling.CustomerId)) return Ok();

            var gebruiker = await _userManager.Users
                .FirstOrDefaultAsync(u => u.MollieKlantId == betaling.CustomerId);
            if (gebruiker == null) return Ok();

            // Uitgestelde start (koppelbetaling tijdens gratis periode)?
            DateTime? startOp = null;
            if (!string.IsNullOrEmpty(betaling.Metadata))
            {
                try
                {
                    using var doc = System.Text.Json.JsonDocument.Parse(betaling.Metadata);
                    if (doc.RootElement.ValueKind == System.Text.Json.JsonValueKind.Object &&
                        doc.RootElement.TryGetProperty("startOp", out var s) &&
                        DateTime.TryParse(s.GetString(), System.Globalization.CultureInfo.InvariantCulture,
                            System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal, out var d))
                        startOp = d.Date;
                }
                catch (System.Text.Json.JsonException) { }
            }
            var vandaag = DateTime.UtcNow.Date;
            if (startOp.HasValue && startOp.Value < vandaag) startOp = vandaag;

            if (betaling.SequenceType == SequenceType.First)
            {
                var abonnementClient = new SubscriptionClient(ApiKey);
                // Mollie kan de webhook vaker aanroepen: maak geen tweede abonnement aan
                var bestaande = await abonnementClient.GetSubscriptionListAsync(gebruiker.MollieKlantId!, null, 50);
                if (!bestaande.Items.Any(a => a.Status == SubscriptionStatus.Active || a.Status == SubscriptionStatus.Pending))
                await abonnementClient.CreateSubscriptionAsync(gebruiker.MollieKlantId!, new SubscriptionRequest
                {
                    Amount = new Amount(Currency.EUR, "10.00"),
                    Interval = "1 month",
                    Description = "RaceCoachFinder maandelijks abonnement",
                    WebhookUrl = $"{BackendUrl}/api/betaling/webhook",
                    // Zonder startdatum schrijft Mollie de eerste €10 dezelfde dag al af, bovenop de eerste
                    // betaling. Dus: na een koppelbetaling op de einddatum van de gratis periode, anders
                    // een maand na de eerste (introductie)betaling, die de eerste maand al dekt.
                    StartDate = startOp ?? vandaag.AddMonths(1)
                });
            }

            gebruiker.AbonnementActief = true;
            // Geldig t/m de start van het abonnement (+ marge voor de afschrijving), anders 1 maand vanaf nu
            gebruiker.AbonnementVerlooptOp = startOp.HasValue
                ? startOp.Value.AddDays(3)
                : DateTime.UtcNow.AddMonths(1).AddDays(3);
            await _userManager.UpdateAsync(gebruiker);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("Webhook fout: " + ex.Message);
        }

        return Ok();
    }
}

public record RijderToegangVerzoek(string? Terug);
