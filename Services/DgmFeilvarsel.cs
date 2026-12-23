using System.Net;
using System.Text;
using System.Text.RegularExpressions;

public sealed record DgmVarsel(
    int Id, string HendelseId, int JobbStatus, int Forsok, DateTime MottattUtc, string? FeilSteg, string? Feilmelding);

public interface IDgmEpost
{
    /// <summary>Returnerer false hvis e-posten ikke ble sendt. Kaster aldri.</summary>
    Task<bool> SendFeilvarselAsync(string emne, string html);
}

/// <summary>
/// Sender én samlet e-post om jobber som har feilet eller blitt stående uten å bli avsluttet.
/// Jobbene leses fra DGM_KO, så varselet kommer også når AltInnGFM har stoppet underveis.
/// </summary>
public sealed class DgmFeilvarsel
{
    // Hindrer gjentatte e-poster dersom e-posten er sendt, men ikke kan merkes som sendt i DGM_KO.
    private static readonly HashSet<(int Id, int Forsok)> Sendt = new();

    private readonly DgmKoeKlient _koe;
    private readonly IDgmEpost _epost;
    private readonly IConfiguration _configuration;
    private readonly ILogger<DgmFeilvarsel> _logger;

    public DgmFeilvarsel(
        DgmKoeKlient koe, IDgmEpost epost, IConfiguration configuration, ILogger<DgmFeilvarsel> logger)
    {
        _koe = koe;
        _epost = epost;
        _configuration = configuration;
        _logger = logger;
    }

    public async Task VarsleAsync(CancellationToken cancellationToken)
    {
        if (!_configuration.GetValue<bool>("DgmNotifications:Enabled")
            || !_configuration.GetValue<bool>("DgmNotifications:SendOnError")
            || string.IsNullOrWhiteSpace(_configuration["DgmNotifications:Recipient"]))
            return;

        var varsler = await _koe.HentVarslerAsync(cancellationToken);
        var nye = varsler.Where(v => !Sendt.Contains((v.Id, v.Forsok))).ToList();

        if (nye.Count > 0)
        {
            string emne = nye.Count == 1
                ? $"DGM feilet - jobb {nye[0].Id}"
                : $"DGM feilet - {nye.Count} jobber";

            if (!await _epost.SendFeilvarselAsync(emne, LagTekst(nye)))
                return; // Prøves igjen neste gang.

            foreach (var v in nye)
                Sendt.Add((v.Id, v.Forsok));

            _logger.LogInformation("Feilvarsel sendt for {Antall} DGM-jobber", nye.Count);
        }

        foreach (var v in varsler)
        {
            await _koe.SettVarsletAsync(v, cancellationToken);
            Sendt.Remove((v.Id, v.Forsok));
        }
    }

    // Selve feilteksten kan inneholde personopplysninger og tas derfor ikke med.
    public static string LagTekst(IReadOnlyCollection<DgmVarsel> varsler)
    {
        var html = new StringBuilder("Følgende DGM-meldinger må følges opp:<br><br>");

        foreach (var v in varsler)
        {
            var mottakere = Regex.Matches(v.Feilmelding ?? "", @"^\[((?:Fellesråd|Krematorium) \d+)\]", RegexOptions.Multiline)
                .Select(m => m.Groups[1].Value).Distinct().ToList();
            var mottatt = DateTime.SpecifyKind(v.MottattUtc, DateTimeKind.Utc).ToLocalTime();

            html.Append($"<b>Jobb {v.Id}</b><br>");
            html.Append(v.JobbStatus == 3
                ? "Behandlingen feilet.<br>"
                : "Jobben ble startet, men aldri avsluttet. Bestillingen kan likevel være registrert.<br>");
            if (!string.IsNullOrWhiteSpace(v.FeilSteg))
                html.Append($"Steg: {WebUtility.HtmlEncode(v.FeilSteg)}<br>");
            if (mottakere.Count > 0)
                html.Append($"Mottaker: {WebUtility.HtmlEncode(string.Join(", ", mottakere))}<br>");
            html.Append($"Mottatt: {mottatt:dd.MM.yyyy HH:mm}<br>");
            html.Append($"Hendelses-ID: {WebUtility.HtmlEncode(v.HendelseId)}<br><br>");
        }

        html.Append("Finn årsaken i G6_Logg:<br>");
        html.Append($"SELECT * FROM dbo.DGM_KO WHERE Id IN ({string.Join(", ", varsler.Select(v => v.Id))})");
        return html.ToString();
    }
}
