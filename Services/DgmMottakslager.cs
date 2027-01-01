using Newtonsoft.Json;

/// <summary>
/// Lagrer DGM-meldinger på disk før de legges i DGM_KO. Filen slettes først når køen har bekreftet meldingen,
/// så ingen melding går tapt når KipWeb5API eller databasen er nede.
/// </summary>
public sealed class DgmMottakslager
{
    private sealed record Melding(string LinkGuid, string Beskrivelse, DateTime MottattUtc);

    // Nye filer hører til et mottak som fortsatt pågår.
    private static readonly TimeSpan MinsteAlder = TimeSpan.FromSeconds(30);

    private readonly ILogger<DgmMottakslager> _logger;
    private bool _varslet;

    public DgmMottakslager(IConfiguration configuration, ILogger<DgmMottakslager> logger)
    {
        _logger = logger;

        string? mappe = configuration["MySettings:DgmMottakMappe"];
        Mappe = string.IsNullOrWhiteSpace(mappe)
            ? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Kirkedata", "DgmMottak")
            : mappe;
    }

    public string Mappe { get; }

    /// <summary>Returnerer filnavnet, eller null hvis meldingen ikke kunne lagres. Kaster aldri.</summary>
    public string? Lagre(string linkGuid, string beskrivelse)
    {
        _logger.LogInformation("NewFuneral {Id} mottatt: {Json}", linkGuid, beskrivelse);

        try
        {
            Directory.CreateDirectory(Mappe);

            string fil = Path.Combine(Mappe, $"{DateTime.UtcNow:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}.json");
            string midlertidig = fil + ".tmp";

            using (var strøm = new FileStream(midlertidig, FileMode.CreateNew, FileAccess.Write))
            {
                using var tekst = new StreamWriter(strøm);
                tekst.Write(JsonConvert.SerializeObject(new Melding(linkGuid, beskrivelse, DateTime.UtcNow)));
                tekst.Flush();
                strøm.Flush(flushToDisk: true);
            }

            File.Move(midlertidig, fil);
            return fil;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "DGM {Id} kunne ikke lagres i {Mappe}", linkGuid, Mappe);
            return null;
        }
    }

    public void Slett(string? fil)
    {
        if (fil == null)
            return;

        try
        {
            File.Delete(fil);
        }
        catch (Exception ex)
        {
            // Meldingen sendes på nytt senere. Det gir ingen ny rad, fordi HendelseId er unik i DGM_KO.
            _logger.LogWarning(ex, "Kunne ikke slette {Fil}", fil);
        }
    }

    /// <summary>Legger meldinger som ikke kom inn i køen, inn på nytt.</summary>
    public async Task SendVentendeAsync(DgmKoeKlient koe, IDgmEpost epost, CancellationToken cancellationToken)
    {
        if (!Directory.Exists(Mappe))
            return;

        var filer = Directory.GetFiles(Mappe, "*.json")
            .Where(f => DateTime.UtcNow - File.GetLastWriteTimeUtc(f) > MinsteAlder)
            .OrderBy(f => f, StringComparer.Ordinal)
            .ToList();

        int feilet = 0;

        for (int i = 0; i < filer.Count; i++)
        {
            try
            {
                var melding = JsonConvert.DeserializeObject<Melding>(await File.ReadAllTextAsync(filer[i], cancellationToken))
                    ?? throw new InvalidDataException("Filen er tom.");

                using var tidsgrense = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                tidsgrense.CancelAfter(TimeSpan.FromSeconds(7));

                await koe.LagreMottakAsync(melding.LinkGuid, melding.Beskrivelse, tidsgrense.Token);
                Slett(filer[i]);

                _logger.LogInformation("DGM {Id} er lagt i køen etter å ha ventet på disk", melding.LinkGuid);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                feilet++;
                _logger.LogError(ex, "DGM i {Fil} kunne ikke legges i køen", filer[i]);

                // Er tjenesten nede, feiler resten også. Avvises bare denne meldingen, prøves de neste.
                bool gjelderBareMeldingen = ex is JsonException or InvalidDataException
                    || ex is HttpRequestException { StatusCode: { } kode } && (int)kode is >= 400 and < 500;

                if (!gjelderBareMeldingen)
                {
                    feilet = filer.Count - i;
                    break;
                }
            }
        }

        if (feilet == 0)
        {
            _varslet = false;
        }
        else if (!_varslet)
        {
            _varslet = await epost.SendFeilvarselAsync(
                "DGM kommer ikke inn i køen",
                $"{feilet} DGM-melding(er) er mottatt, men kunne ikke legges i DGM_KO.<br><br>"
                + $"Meldingene ligger trygt på {Environment.MachineName} i {Mappe}<br>"
                + "De sendes på nytt hvert minutt. Se Event Viewer på samme server for årsaken.");
        }
    }
}
