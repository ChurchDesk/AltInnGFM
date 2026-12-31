using System.Net;
using System.Net.Http.Json;
using System.ServiceModel;
using System.Text;

public enum MedarbeiderResultat
{
    IngenJobb = 0,
    Fullfort = 2,
    Feilet = 3,
    IkkeNoeASynke = 4
}

/// <summary>Metoden i KipWebServices som tar neste jobb i MEDARBEIDER_KO og synker den til Medarbeideren.</summary>
[ServiceContract(Namespace = "https://www.kirkedata.no/")]
public interface IMedarbeiderSynk
{
    [OperationContract(Action = "https://www.kirkedata.no/exeMedarbeiderNesteJobbWS", ReplyAction = "*")]
    [XmlSerializerFormat]
    int exeMedarbeiderNesteJobbWS();
}

public sealed record MedarbeiderVarsel(
    int Id, string Fellesraad, string BestillingGuid, int JobbStatus, int Forsok, DateTime OpprettetUtc);

public sealed class MedarbeiderKoeKlient
{
    private readonly HttpClient _http;
    private readonly string _webserviceUrl;

    public MedarbeiderKoeKlient(HttpClient http, IConfiguration configuration)
    {
        _http = http;
        _webserviceUrl = configuration["MySettings:WebserviceKipUrl"]
            ?? throw new InvalidOperationException("WebserviceKipUrl mangler i appsettings.json");
    }

    public async Task<MedarbeiderResultat> KjorNesteAsync(CancellationToken cancellationToken)
    {
        var binding = new BasicHttpBinding(_webserviceUrl.StartsWith("https", StringComparison.OrdinalIgnoreCase)
            ? BasicHttpSecurityMode.Transport
            : BasicHttpSecurityMode.None)
        {
            // Lengre enn tidsgrensen i KipWebServices, kortere enn reservasjonen på 15 minutter.
            SendTimeout = TimeSpan.FromMinutes(6)
        };

        var fabrikk = new ChannelFactory<IMedarbeiderSynk>(binding, new EndpointAddress(_webserviceUrl));
        try
        {
            // Jobben fullføres i KipWebServices selv om denne tjenesten stoppes mens den venter.
            var synk = fabrikk.CreateChannel();
            return (MedarbeiderResultat)await Task.Run(synk.exeMedarbeiderNesteJobbWS, cancellationToken)
                .WaitAsync(cancellationToken);
        }
        finally
        {
            fabrikk.Abort();
        }
    }

    /// <summary>Jobber som har feilet eller blitt stående, og som det ikke er sendt varsel om.</summary>
    public async Task<List<MedarbeiderVarsel>> HentVarslerAsync(CancellationToken cancellationToken)
    {
        using var svar = await _http.PostAsync("Funksjoner/HentMedarbeiderVarsler", null, cancellationToken);
        svar.EnsureSuccessStatusCode();

        return await svar.Content.ReadFromJsonAsync<List<MedarbeiderVarsel>>(cancellationToken: cancellationToken) ?? new();
    }

    public async Task SettVarsletAsync(MedarbeiderVarsel varsel, CancellationToken cancellationToken)
    {
        using var svar = await _http.PostAsJsonAsync(
            "Funksjoner/SettMedarbeiderVarslet", new { varsel.Id, varsel.Forsok }, cancellationToken);
        svar.EnsureSuccessStatusCode();
    }
}

/// <summary>Sender én samlet e-post om jobber som har feilet eller blitt stående uten å bli avsluttet.</summary>
public sealed class MedarbeiderFeilvarsel
{
    // Hindrer gjentatte e-poster dersom e-posten er sendt, men ikke kan merkes som sendt i MEDARBEIDER_KO.
    private static readonly HashSet<(int Id, int Forsok)> Sendt = new();

    private readonly MedarbeiderKoeKlient _koe;
    private readonly IDgmEpost _epost;
    private readonly ILogger<MedarbeiderFeilvarsel> _logger;

    public MedarbeiderFeilvarsel(MedarbeiderKoeKlient koe, IDgmEpost epost, ILogger<MedarbeiderFeilvarsel> logger)
    {
        _koe = koe;
        _epost = epost;
        _logger = logger;
    }

    public async Task VarsleAsync(CancellationToken cancellationToken)
    {
        var varsler = await _koe.HentVarslerAsync(cancellationToken);
        var nye = varsler.Where(v => !Sendt.Contains((v.Id, v.Forsok))).ToList();

        if (nye.Count > 0)
        {
            string emne = nye.Count == 1
                ? $"Synk til Medarbeideren feilet - jobb {nye[0].Id}"
                : $"Synk til Medarbeideren feilet - {nye.Count} jobber";

            if (!await _epost.SendFeilvarselAsync(emne, LagTekst(nye)))
                return; // Prøves igjen neste gang.

            foreach (var v in nye)
                Sendt.Add((v.Id, v.Forsok));

            _logger.LogInformation("Feilvarsel sendt for {Antall} Medarbeider-jobber", nye.Count);
        }

        foreach (var v in varsler)
        {
            await _koe.SettVarsletAsync(v, cancellationToken);
            Sendt.Remove((v.Id, v.Forsok));
        }
    }

    // Selve feilteksten kan inneholde personopplysninger og tas derfor ikke med.
    public static string LagTekst(IReadOnlyCollection<MedarbeiderVarsel> varsler)
    {
        var html = new StringBuilder("Følgende bestillinger ble ikke synket til Medarbeideren:<br><br>");

        foreach (var v in varsler)
        {
            var opprettet = DateTime.SpecifyKind(v.OpprettetUtc, DateTimeKind.Utc).ToLocalTime();

            html.Append($"<b>Jobb {v.Id}</b><br>");
            html.Append(v.JobbStatus == 3
                ? $"Synken feilet etter {v.Forsok} forsøk.<br>"
                : "Jobben ble startet, men aldri avsluttet. Avtalen kan likevel være opprettet.<br>");
            html.Append($"Fellesråd: {WebUtility.HtmlEncode(v.Fellesraad)}<br>");
            html.Append($"Bestilling: {WebUtility.HtmlEncode(v.BestillingGuid)}<br>");
            html.Append($"Lagret: {opprettet:dd.MM.yyyy HH:mm}<br><br>");
        }

        html.Append("Finn årsaken i G6_Logg:<br>");
        html.Append($"SELECT * FROM dbo.MEDARBEIDER_KO WHERE Id IN ({string.Join(", ", varsler.Select(v => v.Id))})<br><br>");
        html.Append("Sjekk i Medarbeideren om avtalen finnes før jobben kjøres på nytt med dbo.MedarbeiderProvIgjen.");
        return html.ToString();
    }
}

/// <summary>Kjører MEDARBEIDER_KO. Egen tjeneste, så trege kall til Medarbeideren ikke forsinker DGM.</summary>
public sealed class MedarbeiderBackgroundService : BackgroundService
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IConfiguration _configuration;
    private readonly ILogger<MedarbeiderBackgroundService> _logger;

    public MedarbeiderBackgroundService(
        IServiceScopeFactory scopeFactory, IConfiguration configuration, ILogger<MedarbeiderBackgroundService> logger)
    {
        _scopeFactory = scopeFactory;
        _configuration = configuration;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_configuration.GetValue<bool>("MedarbeiderKo:Enabled"))
        {
            _logger.LogInformation("MEDARBEIDER_KO kjøres ikke her (MedarbeiderKo:Enabled er av)");
            return;
        }

        var nesteVarsling = DateTime.UtcNow;

        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                if (DateTime.UtcNow >= nesteVarsling)
                {
                    nesteVarsling = DateTime.UtcNow.AddMinutes(1);
                    await VarsleAsync(stoppingToken);
                }

                await Task.Delay(await KjorNesteAsync(stoppingToken), stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Tjenesten stoppes.
        }
    }

    /// <summary>Returnerer hvor lenge det skal ventes før neste jobb.</summary>
    private async Task<TimeSpan> KjorNesteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await using var scope = _scopeFactory.CreateAsyncScope();
            var resultat = await scope.ServiceProvider.GetRequiredService<MedarbeiderKoeKlient>().KjorNesteAsync(stoppingToken);

            if (resultat == MedarbeiderResultat.Feilet)
                _logger.LogWarning("En jobb i MEDARBEIDER_KO feilet. Se Feilmelding i tabellen");

            return resultat == MedarbeiderResultat.IngenJobb ? TimeSpan.FromSeconds(5) : TimeSpan.Zero;
        }
        catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
        {
            // Er KipWebServices nede, skal ikke loggen fylles hvert 5. sekund.
            _logger.LogError(ex, "Kunne ikke kjøre MEDARBEIDER_KO");
            return TimeSpan.FromMinutes(1);
        }
    }

    // Feil i varslingen skal ikke stoppe køen.
    private async Task VarsleAsync(CancellationToken stoppingToken)
    {
        try
        {
            await using var scope = _scopeFactory.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<MedarbeiderFeilvarsel>().VarsleAsync(stoppingToken);
        }
        catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
        {
            _logger.LogError(ex, "Feil i varsling om MEDARBEIDER_KO");
        }
    }
}
