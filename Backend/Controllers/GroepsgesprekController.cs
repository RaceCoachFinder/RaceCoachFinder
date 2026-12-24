using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Backend.Data;
using Backend.Models;
using Backend.Services;
using System.Security.Claims;

namespace Backend.Controllers;

[ApiController]
[Route("api/[controller]")]
[Authorize]
public class GroepsgesprekController : ControllerBase
{
    private readonly AppDbContext _context;
    private readonly UserManager<ApplicationUser> _userManager;

    public GroepsgesprekController(AppDbContext context, UserManager<ApplicationUser> userManager)
    {
        _context = context;
        _userManager = userManager;
    }

    [HttpGet]
    public async Task<IActionResult> GetMijnGroepen()
    {
        var mijnId = User.FindFirstValue(ClaimTypes.NameIdentifier);

        var groepIds = await _context.GroepsgesprekLeden
            .Where(l => l.GebruikerId == mijnId)
            .Select(l => l.GroepsgesprekId)
            .ToListAsync();

        var groepen = await _context.Groepsgesprekken
            .Where(g => groepIds.Contains(g.Id))
            .ToListAsync();

        var resultaat = new List<object>();

        // Rollen van alle leden in één keer ophalen
        var alleLeden = await _context.GroepsgesprekLeden
            .Where(l => groepIds.Contains(l.GroepsgesprekId))
            .ToListAsync();
        var lidIds = alleLeden.Select(l => l.GebruikerId).Distinct().ToList();
        var rollen = await _context.Users
            .Where(u => lidIds.Contains(u.Id))
            .ToDictionaryAsync(u => u.Id, u => u.Rol ?? "");

        foreach (var g in groepen)
        {
            var leden = alleLeden.Where(l => l.GroepsgesprekId == g.Id).ToList();
            var bepaalRol = await RolBepaler(g, rollen);

            var jouwLid = leden.FirstOrDefault(l => l.GebruikerId == mijnId);

            var aantalOngelezen = await _context.Groepsberichten
                .CountAsync(b => b.GroepsgesprekId == g.Id
                    && b.VanGebruikerId != mijnId
                    && b.AangemaaktOp > (jouwLid!.LaatstGelezen ?? DateTime.MinValue));

            var laatste = await _context.Groepsberichten
                .Where(b => b.GroepsgesprekId == g.Id)
                .OrderByDescending(b => b.AangemaaktOp)
                .FirstOrDefaultAsync();

            resultaat.Add(new
            {
                GroepsId = g.Id,
                g.Naam,
                g.CoachAanbodId,
                g.RijderAanvraagId,
                Leden = leden.Select(l => l.GebruikerNaam).ToList(),
                LedenLijst = leden.Select(l => new { l.GebruikerId, l.GebruikerNaam, Rol = bepaalRol(l.GebruikerId) }).ToList(),
                IsBeheerder = g.AangemaaktDoorId == mijnId,
                BeheerderId = g.AangemaaktDoorId,
                AantalOngelezen = aantalOngelezen,
                LaatsteBericht = laatste?.Tekst ?? "",
                LaatsteTijd = laatste?.AangemaaktOp ?? g.AangemaaktOp
            });
        }

        return Ok(resultaat);
    }

    // Rol van een lid in deze groep: "Coach" of "Rijder". Iemand met één rol krijgt die rol; bij iemand met
    // beide rollen bepaalt zijn plek in de groep het (coach van de training, of de rijder(s) van het verzoek).
    private async Task<Func<string, string>> RolBepaler(Groepsgesprek g, Dictionary<string, string> rollen)
    {
        var coaches = new HashSet<string>();
        var rijders = new HashSet<string>();
        if (g.CoachAanbodId > 0)
        {
            var aanbod = await _context.CoachAanboden.FindAsync(g.CoachAanbodId);
            if (aanbod != null) coaches.Add(aanbod.CoachGebruikerId);
            coaches.UnionWith(await _context.CoachAanbodUitnodigingen
                .Where(u => u.CoachAanbodId == g.CoachAanbodId && u.Status != "Afgewezen")
                .Select(u => u.CoachGebruikerId).ToListAsync());
        }
        if (g.RijderAanvraagId != null)
        {
            coaches.Add(g.AangemaaktDoorId); // de coach die op het verzoek reageerde
            var voorstel = await _context.TrainingVoorstellen.FirstOrDefaultAsync(v => v.GroepsgesprekId == g.Id);
            if (voorstel != null)
            {
                coaches.Add(voorstel.OrganisatorId);
                try
                {
                    foreach (var c in System.Text.Json.JsonDocument.Parse(voorstel.CoachesJson).RootElement.EnumerateArray())
                        if (c.TryGetProperty("id", out var id) && id.GetString() is string cid) coaches.Add(cid);
                }
                catch { }
            }
            var aanvraag = await _context.RijderAanvragen.FindAsync(g.RijderAanvraagId.Value);
            if (aanvraag != null)
            {
                rijders.Add(aanvraag.RijderId);
                try
                {
                    foreach (var r in System.Text.Json.JsonDocument.Parse(aanvraag.UitgenodigdeRijders).RootElement.EnumerateArray())
                        if (r.TryGetProperty("id", out var id) && id.GetString() is string rid) rijders.Add(rid);
                }
                catch { }
            }
        }

        return gebruikerId =>
        {
            var eigen = (rollen.GetValueOrDefault(gebruikerId) ?? "").Split(',').Select(x => x.Trim()).Where(x => x != "").ToList();
            var isCoach = eigen.Contains("Coach");
            var isRijder = eigen.Contains("Rijder");
            if (isCoach && !isRijder) return "Coach";
            if (isRijder && !isCoach) return "Rijder";
            if (!isCoach && !isRijder) return eigen.FirstOrDefault() ?? "";
            // Beide rollen: kijk naar de plek in deze groep
            if (rijders.Contains(gebruikerId)) return "Rijder";
            if (coaches.Contains(gebruikerId)) return "Coach";
            if (g.CoachAanbodId > 0) return "Rijder";      // meegedaan via 'Reageren op activiteit'
            if (g.RijderAanvraagId != null) return "Coach"; // gereageerd op het verzoek als coach
            return "Coach & rijder";
        };
    }

    // Maak zelf een groepsgesprek aan met gekozen gebruikers
    [HttpPost]
    public async Task<IActionResult> MaakGroep([FromBody] NieuweGroepVerzoek verzoek, [FromServices] RijderToegangService toegang)
    {
        var mijnId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        var ik = await _userManager.FindByIdAsync(mijnId!);
        if (ik == null) return Unauthorized();

        var naam = (verzoek.Naam ?? "").Trim();
        if (naam.Length == 0) return BadRequest("Geef de groep een naam.");
        if (naam.Length > 80) return BadRequest("Groepsnaam mag maximaal 80 tekens zijn.");

        var ledenIds = (verzoek.LedenIds ?? new List<string>())
            .Where(id => !string.IsNullOrWhiteSpace(id) && id != mijnId)
            .Distinct()
            .ToList();
        if (ledenIds.Count == 0) return BadRequest("Kies minimaal één andere deelnemer.");
        if (ledenIds.Count > 50) return BadRequest("Een groep mag maximaal 50 deelnemers hebben.");

        var leden = await _userManager.Users
            .Where(u => ledenIds.Contains(u.Id) && u.Rol != "Admin")
            .Select(u => new { u.Id, u.Naam })
            .ToListAsync();
        if (leden.Count != ledenIds.Count) return BadRequest("Een of meer gebruikers zijn niet gevonden.");
        if (await toegang.ControleerContactAsync(mijnId!) is { } geenToegang) return StatusCode(402, geenToegang);

        // CoachAanbodId = 0: losse groep, niet gekoppeld aan een activiteit
        var groep = new Groepsgesprek
        {
            CoachAanbodId = 0,
            Naam = naam,
            AangemaaktDoorId = mijnId!,
            AangemaaktOp = DateTime.UtcNow
        };
        _context.Groepsgesprekken.Add(groep);
        await _context.SaveChangesAsync();

        var nu = DateTime.UtcNow;
        _context.GroepsgesprekLeden.Add(new GroepsgesprekLid
        {
            GroepsgesprekId = groep.Id, GebruikerId = mijnId!, GebruikerNaam = ik.Naam,
            ToegetreedOp = nu, LaatstGelezen = nu
        });
        foreach (var l in leden)
        {
            _context.GroepsgesprekLeden.Add(new GroepsgesprekLid
            {
                GroepsgesprekId = groep.Id, GebruikerId = l.Id, GebruikerNaam = l.Naam, ToegetreedOp = nu
            });
        }
        _context.Groepsberichten.Add(new Groepsbericht
        {
            GroepsgesprekId = groep.Id,
            VanGebruikerId = mijnId!,
            VanNaam = ik.Naam,
            Tekst = $"👥 {ik.Naam} heeft de groep \"{naam}\" aangemaakt.",
            AangemaaktOp = nu
        });
        await _context.SaveChangesAsync();

        return Ok(new
        {
            GroepsId = groep.Id,
            groep.Naam,
            Leden = new[] { ik.Naam }.Concat(leden.Select(l => l.Naam)).ToList()
        });
    }

    [HttpGet("{id}/berichten")]
    public async Task<IActionResult> GetBerichten(int id)
    {
        var mijnId = User.FindFirstValue(ClaimTypes.NameIdentifier);

        var lid = await _context.GroepsgesprekLeden
            .FirstOrDefaultAsync(l => l.GroepsgesprekId == id && l.GebruikerId == mijnId);
        if (lid == null) return Forbid();

        var berichten = await _context.Groepsberichten
            .Where(b => b.GroepsgesprekId == id)
            .OrderBy(b => b.AangemaaktOp)
            .ToListAsync();

        lid.LaatstGelezen = DateTime.UtcNow;
        await _context.SaveChangesAsync();

        return Ok(berichten);
    }

    [HttpPost("{id}/bericht")]
    public async Task<IActionResult> StuurBericht(int id, [FromBody] GroepsBerichtVerzoek verzoek, [FromServices] RijderToegangService toegang)
    {
        var mijnId = User.FindFirstValue(ClaimTypes.NameIdentifier);

        var lid = await _context.GroepsgesprekLeden
            .FirstOrDefaultAsync(l => l.GroepsgesprekId == id && l.GebruikerId == mijnId);
        if (lid == null) return Forbid();

        if (string.IsNullOrWhiteSpace(verzoek.Tekst))
            return BadRequest("Bericht mag niet leeg zijn.");

        if (await toegang.ControleerContactAsync(mijnId!) is { } geenToegang) return StatusCode(402, geenToegang);

        var bericht = new Groepsbericht
        {
            GroepsgesprekId = id,
            VanGebruikerId = mijnId!,
            VanNaam = lid.GebruikerNaam,
            Tekst = verzoek.Tekst.Trim(),
            AangemaaktOp = DateTime.UtcNow
        };

        _context.Groepsberichten.Add(bericht);
        lid.LaatstGelezen = DateTime.UtcNow;
        await _context.SaveChangesAsync();

        return Ok(bericht);
    }

    // Verwijder eigen groepsbericht
    [HttpDelete("{id}/bericht/{berichtId:int}")]
    public async Task<IActionResult> VerwijderGroepsBericht(int id, int berichtId)
    {
        var mijnId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        var bericht = await _context.Groepsberichten.FindAsync(berichtId);
        if (bericht == null || bericht.GroepsgesprekId != id) return NotFound();
        if (bericht.VanGebruikerId != mijnId) return Forbid();

        _context.Groepsberichten.Remove(bericht);
        await _context.SaveChangesAsync();
        return NoContent();
    }

    // Bewerk eigen groepsbericht
    [HttpPut("{id}/bericht/{berichtId:int}")]
    public async Task<IActionResult> BewerkGroepsBericht(int id, int berichtId, [FromBody] GroepsBerichtVerzoek verzoek)
    {
        var mijnId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        var bericht = await _context.Groepsberichten.FindAsync(berichtId);
        if (bericht == null || bericht.GroepsgesprekId != id) return NotFound();
        if (bericht.VanGebruikerId != mijnId) return Forbid();
        if (string.IsNullOrWhiteSpace(verzoek.Tekst)) return BadRequest("Bericht mag niet leeg zijn.");

        bericht.Tekst = verzoek.Tekst.Trim();
        bericht.BewerktOp = DateTime.UtcNow;
        await _context.SaveChangesAsync();
        return Ok(bericht);
    }

    // Beheerder (aanmaker van de groep) verwijdert een lid uit de groep
    [HttpDelete("{id}/leden/{gebruikerId}")]
    public async Task<IActionResult> VerwijderLid(int id, string gebruikerId, [FromServices] Backend.Services.WachtlijstMelder melder)
    {
        var mijnId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        var groep = await _context.Groepsgesprekken.FindAsync(id);
        if (groep == null) return NotFound("Groep niet gevonden.");
        if (groep.AangemaaktDoorId != mijnId)
            return StatusCode(403, "Alleen de beheerder van de groep kan leden verwijderen.");
        if (gebruikerId == mijnId)
            return BadRequest("Je kunt jezelf niet verwijderen. Gebruik 'Groep verlaten'.");

        var lid = await _context.GroepsgesprekLeden
            .FirstOrDefaultAsync(l => l.GroepsgesprekId == id && l.GebruikerId == gebruikerId);
        if (lid == null) return NotFound("Deze persoon zit niet (meer) in de groep.");

        var beheerder = await _context.GroepsgesprekLeden
            .FirstOrDefaultAsync(l => l.GroepsgesprekId == id && l.GebruikerId == mijnId);

        _context.GroepsgesprekLeden.Remove(lid);
        // Onthouden, zodat diegene zich niet zelf opnieuw via de training kan aanmelden
        if (!await _context.GroepsgesprekVerwijderingen.AnyAsync(v => v.GroepsgesprekId == id && v.GebruikerId == gebruikerId))
            _context.GroepsgesprekVerwijderingen.Add(new GroepsgesprekVerwijdering
            {
                GroepsgesprekId = id,
                GebruikerId = gebruikerId,
                VerwijderdOp = DateTime.UtcNow
            });
        _context.Groepsberichten.Add(new Groepsbericht
        {
            GroepsgesprekId = id,
            VanGebruikerId = mijnId!,
            VanNaam = beheerder?.GebruikerNaam ?? "Beheerder",
            Tekst = $"🚫 {lid.GebruikerNaam} is uit de groep verwijderd.",
            AangemaaktOp = DateTime.UtcNow
        });
        await _context.SaveChangesAsync();
        if (groep.CoachAanbodId > 0) await melder.MeldAlsPlekVrijAsync(groep.CoachAanbodId);
        return NoContent();
    }

    // Beheerder (aanmaker van de groep) voegt iemand toe; ook iemand die eerder verwijderd is
    [HttpPost("{id}/leden")]
    public async Task<IActionResult> VoegLidToe(int id, [FromBody] LidToevoegenVerzoek verzoek)
    {
        var mijnId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        var groep = await _context.Groepsgesprekken.FindAsync(id);
        if (groep == null) return NotFound("Groep niet gevonden.");
        if (groep.AangemaaktDoorId != mijnId)
            return StatusCode(403, "Alleen de beheerder van de groep kan leden toevoegen.");

        var nieuw = await _userManager.FindByIdAsync(verzoek.GebruikerId ?? "");
        if (nieuw == null || nieuw.Rol == "Admin") return NotFound("Gebruiker niet gevonden.");

        if (await _context.GroepsgesprekLeden.AnyAsync(l => l.GroepsgesprekId == id && l.GebruikerId == nieuw.Id))
            return BadRequest($"{nieuw.Naam} zit al in de groep.");
        if (await _context.GroepsgesprekLeden.CountAsync(l => l.GroepsgesprekId == id) >= 50)
            return BadRequest("Een groep mag maximaal 50 deelnemers hebben.");

        var beheerder = await _context.GroepsgesprekLeden
            .FirstOrDefaultAsync(l => l.GroepsgesprekId == id && l.GebruikerId == mijnId);

        _context.GroepsgesprekLeden.Add(new GroepsgesprekLid
        {
            GroepsgesprekId = id,
            GebruikerId = nieuw.Id,
            GebruikerNaam = nieuw.Naam,
            ToegetreedOp = DateTime.UtcNow
        });
        // Eerder verwijderd? Door de beheerder weer toegevoegd, dus blokkade opheffen
        _context.GroepsgesprekVerwijderingen.RemoveRange(
            _context.GroepsgesprekVerwijderingen.Where(v => v.GroepsgesprekId == id && v.GebruikerId == nieuw.Id));
        _context.Groepsberichten.Add(new Groepsbericht
        {
            GroepsgesprekId = id,
            VanGebruikerId = mijnId!,
            VanNaam = beheerder?.GebruikerNaam ?? "Beheerder",
            Tekst = $"➕ {nieuw.Naam} is aan de groep toegevoegd.",
            AangemaaktOp = DateTime.UtcNow
        });
        await _context.SaveChangesAsync();
        return Ok(new { gebruikerId = nieuw.Id, gebruikerNaam = nieuw.Naam });
    }

    [HttpDelete("{id}/verlaten")]
    public async Task<IActionResult> Verlaten(int id, [FromServices] Backend.Services.WachtlijstMelder melder)
    {
        var mijnId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        var lid = await _context.GroepsgesprekLeden
            .FirstOrDefaultAsync(l => l.GroepsgesprekId == id && l.GebruikerId == mijnId);
        if (lid == null) return NotFound();
        var groep = await _context.Groepsgesprekken.FindAsync(id);
        _context.GroepsgesprekLeden.Remove(lid);
        _context.Groepsberichten.Add(new Groepsbericht
        {
            GroepsgesprekId = id, VanGebruikerId = mijnId!, VanNaam = lid.GebruikerNaam,
            Tekst = $"👋 {lid.GebruikerNaam} heeft de groep verlaten.", AangemaaktOp = DateTime.UtcNow
        });
        await _context.SaveChangesAsync();
        // Leeg? Dan gaat de groep met alle berichten uit de database. Anders: misschien een plek vrij voor de wachtlijst.
        await Backend.Services.GroepOpruimer.VerwijderLegeGroepenAsync(_context, new[] { id });
        if (groep?.CoachAanbodId > 0) await melder.MeldAlsPlekVrijAsync(groep.CoachAanbodId);
        return NoContent();
    }

    [HttpPost("{id}/betaalverzoek")]
    [Authorize(Roles = "Coach")]
    public async Task<IActionResult> StuurBetaalverzoek(int id, [FromBody] GroepsBetaalverzoekVerzoek verzoek, [FromServices] Backend.Services.FactuurService facturen, [FromServices] Backend.Services.MollieConnectService connect)
    {
        var coachId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        var coach = await _userManager.FindByIdAsync(coachId!);
        if (coach == null) return Unauthorized();

        // Online via het eigen Mollie-account van de coach, of (zonder Mollie) via overmaken
        var (betaalKeuze, geenBetaalWijze) = await connect.BetaalKeuzeAsync(coach.Id);
        if (betaalKeuze == null) return BadRequest(geenBetaalWijze);
        var betaalLink = Backend.Services.FactuurService.ControleerBetaalLink(verzoek.BetaalLink);
        if (betaalLink == "") return BadRequest("De betaalverzoek-link klopt niet. Plak de volledige link (die begint met https://).");

        if (string.IsNullOrWhiteSpace(verzoek.Omschrijving)) return BadRequest("Omschrijving is verplicht.");
        if (verzoek.Bedrag <= 0) return BadRequest("Bedrag moet groter zijn dan 0.");

        var mijnLid = await _context.GroepsgesprekLeden
            .FirstOrDefaultAsync(l => l.GroepsgesprekId == id && l.GebruikerId == coachId);
        if (mijnLid == null) return Forbid();

        var alleAnderen = await _context.GroepsgesprekLeden
            .Where(l => l.GroepsgesprekId == id && l.GebruikerId != coachId)
            .ToListAsync();
        // Alleen de rijders krijgen een betaalverzoek, niet de (mede)coaches van de training
        var groep = await _context.Groepsgesprekken.FindAsync(id);
        var anderIds = alleAnderen.Select(l => l.GebruikerId).ToList();
        var rollen = await _context.Users.Where(u => anderIds.Contains(u.Id)).ToDictionaryAsync(u => u.Id, u => u.Rol ?? "");
        var bepaalRol = await RolBepaler(groep!, rollen);
        var rijderIds = alleAnderen.Where(l => bepaalRol(l.GebruikerId) != "Coach").Select(l => l.GebruikerId).ToList();
        if (rijderIds.Count == 0) return BadRequest("Er zitten geen rijders in deze groep.");

        // Elke rijder krijgt een eigen factuur (PDF + mail) met het volgende doorlopende factuurnummer
        int aantalVerstuurd = 0;
        var fouten = new List<string>();
        foreach (var rijderId in rijderIds)
        {
            var rijder = await _userManager.FindByIdAsync(rijderId);
            if (rijder == null) continue;
            var nummer = await facturen.VolgendNummerAsync(coach.Id);
            var (_, fout) = await facturen.MaakEnVerstuurAsync(coach, rijder, verzoek.Omschrijving, verzoek.Bedrag,
                nummer, verzoek.BetalingsTermijn, verzoek.FactuurJson, betaalKeuze, betaalLink);
            if (!string.IsNullOrEmpty(fout)) fouten.Add($"{rijder.Naam}: {fout}");
            aantalVerstuurd++;
        }

        _context.Groepsberichten.Add(new Groepsbericht
        {
            GroepsgesprekId = id,
            VanGebruikerId = coachId!,
            VanNaam = coach.Naam,
            Tekst = $"💶 Betaalverzoek verstuurd — {verzoek.Omschrijving.Trim()} — €{verzoek.Bedrag.ToString("0.00", new System.Globalization.CultureInfo("nl-NL"))} p.p.\n📲 Elke rijder kan betalen via het persoonlijk gesprek.",
            AangemaaktOp = DateTime.UtcNow
        });

        await _context.SaveChangesAsync();
        return Ok(new { aantalVerstuurd, emailFout = string.Join(" | ", fouten) });
    }

    // Geeft de uitgenodigde rijders terug van de aanvraag waarmee deze chat gekoppeld is
    [HttpGet("{id}/uitgenodigde-rijders")]
    public async Task<IActionResult> GetUitgenodigdeRijders(int id)
    {
        var mijnId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        var lid = await _context.GroepsgesprekLeden
            .FirstOrDefaultAsync(l => l.GroepsgesprekId == id && l.GebruikerId == mijnId);
        if (lid == null) return Forbid();

        var groep = await _context.Groepsgesprekken.FindAsync(id);
        if (groep?.RijderAanvraagId == null) return Ok(Array.Empty<object>());

        var aanvraag = await _context.RijderAanvragen.FindAsync(groep.RijderAanvraagId.Value);
        if (aanvraag == null) return Ok(Array.Empty<object>());

        try
        {
            var rijders = System.Text.Json.JsonSerializer.Deserialize<List<System.Text.Json.JsonElement>>(
                aanvraag.UitgenodigdeRijders);
            return Ok(rijders ?? new List<System.Text.Json.JsonElement>());
        }
        catch
        {
            return Ok(Array.Empty<object>());
        }
    }

    [HttpPost("deelnemen/{aanbodId}")]
    public async Task<IActionResult> Deelnemen(int aanbodId, [FromServices] RijderToegangService toegang)
    {
        var mijnId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        var gebruiker = await _userManager.FindByIdAsync(mijnId!);
        if (gebruiker == null) return Unauthorized();

        var aanbod = await _context.CoachAanboden.FindAsync(aanbodId);
        if (aanbod == null) return NotFound("Deze training bestaat niet meer.");

        var groep = await _context.Groepsgesprekken
            .FirstOrDefaultAsync(g => g.CoachAanbodId == aanbodId);

        if (groep == null)
            return NotFound("Groepsgesprek niet gevonden voor deze aanbieding.");

        if (await _context.GroepsgesprekVerwijderingen.AnyAsync(v => v.GroepsgesprekId == groep.Id && v.GebruikerId == mijnId))
            return StatusCode(403, "Je bent door de beheerder uit deze groep verwijderd en kunt je niet opnieuw aanmelden.");

        var isAlLid = await _context.GroepsgesprekLeden
            .AnyAsync(l => l.GroepsgesprekId == groep.Id && l.GebruikerId == mijnId);

        if (!isAlLid)
        {
            // Nieuwe deelnemer: training moet nog online staan en mag niet vol zijn (coaches mogen altijd)
            var isCoach = await Backend.Services.AanbodPlekken.IsCoachVanAsync(_context, aanbod, mijnId!);
            if (!isCoach)
            {
                if (!aanbod.IsActief || aanbod.Datum.Date < DateTime.UtcNow.Date)
                    return BadRequest("Op deze training kun je niet meer reageren.");
                if (aanbod.MaxRijders.HasValue && await Backend.Services.AanbodPlekken.AantalRijdersAsync(_context, aanbod) >= aanbod.MaxRijders.Value)
                    return StatusCode(409, "Deze training zit vol. Zet een melding aan, dan hoor je het als er een plek vrijkomt.");
            }
            if (await toegang.ControleerContactAsync(mijnId!) is { } geenToegang) return StatusCode(402, geenToegang);

            // Van de wachtlijst af: je doet nu mee
            _context.AanbodWachtlijsten.RemoveRange(_context.AanbodWachtlijsten.Where(w => w.CoachAanbodId == aanbodId && w.GebruikerId == mijnId));

            _context.GroepsgesprekLeden.Add(new GroepsgesprekLid
            {
                GroepsgesprekId = groep.Id,
                GebruikerId = mijnId!,
                GebruikerNaam = gebruiker.Naam,
                ToegetreedOp = DateTime.UtcNow
            });
            _context.Groepsberichten.Add(new Groepsbericht
            {
                GroepsgesprekId = groep.Id,
                VanGebruikerId = mijnId!,
                VanNaam = gebruiker.Naam,
                Tekst = $"👋 {gebruiker.Naam} heeft gereageerd op de activiteit.",
                AangemaaktOp = DateTime.UtcNow
            });
            await _context.SaveChangesAsync();
        }

        return Ok(new { groepsgesprekId = groep.Id, groepsNaam = groep.Naam });
    }
}

public record GroepsBerichtVerzoek(string Tekst);
public record LidToevoegenVerzoek(string? GebruikerId);
public record NieuweGroepVerzoek(string? Naam, List<string>? LedenIds);
public record GroepsBetaalverzoekVerzoek(
    string Omschrijving,
    decimal Bedrag,
    string? FactuurnummerTekst = null,
    int BetalingsTermijn = 14,
    string? FactuurJson = null,
    string? BetaalLink = null
);
