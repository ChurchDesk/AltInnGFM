using KipWeb5API;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Threading;
using System.Threading.Tasks;

// Legg i samme navnerom som DgmBackgroundService, eller importer navnerommet.
// Importer også navnerommet for NewFuneralItem.
public sealed record DgmJobb(
    int Id, string LoggGuid, string LinkGuid, string Beskrivelse, Guid Reservasjon);

public sealed record DgmMottak(int Response, string LoggGuid);

/// <summary>Feil med navn på steget der den oppstod.</summary>
public sealed class DgmStegException : Exception
{
    private const int MaksLengde = 4000;

    public DgmStegException(string steg, string melding, Exception? indre = null, int? httpStatus = null)
        : base(melding.Length > MaksLengde ? melding[..MaksLengde] + "…" : melding, indre)
    {
        Steg = steg;
        HttpStatus = httpStatus;
    }

    public string Steg { get; }
    public int? HttpStatus { get; }

    public static DgmStegException FraHttp(string steg, int httpStatus, string? svar) =>
        new(steg, $"HTTP {httpStatus}: {(string.IsNullOrWhiteSpace(svar) ? "tomt svar" : svar)}", null, httpStatus);
}

public interface IDgmRegistrering
{
    /// <summary>Ingen av mottakerne i meldingen er våre kunder.</summary>
    const int IkkeKunde = 204;

    // Returner 200 bare når hele jobben er ferdig, og IkkeKunde når det ikke var noe å behandle.
    Task<int> RegistrerNewFuneralAsync(
        NewFuneralItem item, string id, string loggGuid, CancellationToken cancellationToken);
}

public sealed class DgmKoeKlient
{
    private readonly HttpClient _http;

    public DgmKoeKlient(HttpClient http) => _http = http;

    public async Task<DgmMottak> LagreMottakAsync(string linkGuid, string beskrivelse, CancellationToken cancellationToken)
    {
        using var svar = await _http.PostAsJsonAsync("Funksjoner/SetLoggDgmMottak", new { linkGuid, beskrivelse }, cancellationToken);
        svar.EnsureSuccessStatusCode();

        var mottak = await svar.Content.ReadFromJsonAsync<DgmMottak>(
            cancellationToken: cancellationToken);

        if (mottak?.Response != 200 || !Guid.TryParse(mottak.LoggGuid, out _))
            throw new InvalidOperationException("G6 bekreftet ikke lagring av DGM.");

        return mottak;
    }

    public async Task<DgmJobb?> ReserverNesteAsync(CancellationToken cancellationToken)
    {
        using var svar = await _http.PostAsync(
            "Funksjoner/ReserverNesteDgm", null, cancellationToken);

        if (svar.StatusCode == HttpStatusCode.NoContent)
            return null;

        svar.EnsureSuccessStatusCode();

        return await svar.Content.ReadFromJsonAsync<DgmJobb>(
            cancellationToken: cancellationToken)
            ?? throw new InvalidOperationException("G6 returnerte ingen jobbdata.");
    }

    public async Task LagreFeilAsync(DgmJobb jobb, string steg, string feilmelding, CancellationToken cancellationToken)
    {
        using var svar = await _http.PostAsJsonAsync(
            "Funksjoner/LagreDgmFeil",
            new { jobb.Id, jobb.Reservasjon, steg, feilmelding }, cancellationToken);
        svar.EnsureSuccessStatusCode();
    }

    /// <summary>Jobber som har feilet eller blitt stående, og som det ikke er sendt varsel om.</summary>
    public async Task<List<DgmVarsel>> HentVarslerAsync(CancellationToken cancellationToken)
    {
        using var svar = await _http.PostAsync("Funksjoner/HentDgmVarsler", null, cancellationToken);
        svar.EnsureSuccessStatusCode();

        return await svar.Content.ReadFromJsonAsync<List<DgmVarsel>>(
            cancellationToken: cancellationToken) ?? new();
    }

    public async Task SettVarsletAsync(DgmVarsel varsel, CancellationToken cancellationToken)
    {
        using var svar = await _http.PostAsJsonAsync(
            "Funksjoner/SettDgmVarslet", new { varsel.Id, varsel.Forsok }, cancellationToken);
        svar.EnsureSuccessStatusCode();
    }

    public async Task AvsluttAsync(DgmJobb jobb, bool fullfort, bool ikkeKunde, CancellationToken cancellationToken)
    {
        using var svar = await _http.PostAsJsonAsync(
            "Funksjoner/AvsluttDgmJobb",
            new { jobb.Id, jobb.Reservasjon, fullfort, ikkeKunde }, cancellationToken);
        svar.EnsureSuccessStatusCode();
    }
}

public sealed class DgmBehandling
{
    private readonly DgmKoeKlient _koe;
    private readonly IDgmRegistrering _registrering;
    private readonly ILogger<DgmBehandling> _logger;

    public DgmBehandling(
        DgmKoeKlient koe, IDgmRegistrering registrering, ILogger<DgmBehandling> logger)
    {
        _koe = koe;
        _registrering = registrering;
        _logger = logger;
    }

    public async Task<bool> BehandleNesteAsync(CancellationToken cancellationToken)
    {
        var jobb = await _koe.ReserverNesteAsync(cancellationToken);
        if (jobb == null)
            return false;

        bool fullfort;
        bool ikkeKunde = false;
        try
        {
            var item = JsonConvert.DeserializeObject<NewFuneralItem>(jobb.Beskrivelse)
                ?? throw new InvalidOperationException("Jobben mangler DGM-data.");

            int resultat = await _registrering.RegistrerNewFuneralAsync(
                item, jobb.LinkGuid, jobb.LoggGuid, cancellationToken);

            ikkeKunde = resultat == IDgmRegistrering.IkkeKunde;
            fullfort = resultat == 200 || ikkeKunde;

            if (!fullfort)
                throw new DgmStegException("Validering", "Jobben mangler data fra DGM.");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Resultatet kan være ukjent ved nedstenging. Reservasjonen blir stående.
            throw;
        }
        catch (Exception ex)
        {
            var steg = (ex as DgmStegException)?.Steg ?? "Ukjent";
            var melding = ex is DgmStegException ? ex.Message : $"{ex.GetType().Name}: {ex.Message}";

            _logger.LogError(ex, "DGM-jobb {Id} ({LinkGuid}) feilet i {Steg}", jobb.Id, jobb.LinkGuid, steg);
            fullfort = false;

            try
            {
                await _koe.LagreFeilAsync(jobb, steg, melding, cancellationToken);
            }
            catch (Exception loggEx)
            {
                // Jobben skal avsluttes selv om årsaken ikke kunne lagres.
                _logger.LogError(loggEx, "Kunne ikke lagre feilårsak for DGM-jobb {Id}", jobb.Id);
            }
        }

        // Ved kommunikasjonsfeil her blir jobben ikke kjørt på nytt automatisk.
        await _koe.AvsluttAsync(jobb, fullfort, ikkeKunde, cancellationToken);
        return true;
    }
}
