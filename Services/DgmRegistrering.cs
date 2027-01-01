using kip.kirkedata.webservices;
using KipWeb5API;
using KipWeb5API.Controllers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

// Bruk samme namespace som i DgmBehandling.cs.
// Legg til using for NewFuneralItem, LoggItem og de andre modellene ved behov.

public sealed class DgmRegistrering : IDgmRegistrering, IDgmEpost
{
    private readonly IConfiguration Configuration;
    private readonly ILogger<DgmRegistrering> _logger;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<DigiGFMController> _digiLogger;
    private readonly DgmKoeKlient _dgmKoe;

    KipWebServiceSoapClient kw = new KipWebServiceSoapClient(new KipWebServiceSoapClient.EndpointConfiguration());

    public DgmRegistrering(IConfiguration configuration, ILogger<DgmRegistrering> logger, IHttpClientFactory httpClientFactory, ILogger<DigiGFMController> digiLogger, DgmKoeKlient dgmKoe)
    {
        Configuration = configuration;
        _logger = logger;
        _httpClientFactory = httpClientFactory;
        _digiLogger = digiLogger;
        _dgmKoe = dgmKoe;

        string url = configuration["MySettings:WebserviceKipUrl"] ?? throw new InvalidOperationException("WebserviceKipUrl mangler i appsettings.json");
        kw.Endpoint.Address = new System.ServiceModel.EndpointAddress(url);
    }

    public async Task<int> RegistrerNewFuneralAsync(NewFuneralItem item, string id, string loggGuid, CancellationToken cancellationToken)
    {
        if (item.data == null)
            return 400;

        cancellationToken.ThrowIfCancellationRequested();

        var loggStatusItem = new LoggItem
        {
            Logg_guid = loggGuid
        };

        // Erstatt linjen under med registreringsblokken fra NewFuneral.
        AccountLogOnInfoItem logonInfo = new();
        LoggItem loggItem = new();
        string loggJson = "";
        string res = "";
        string json = "";
        string locId = "";

        logonInfo.Server = "officedb.kirkedata.no";
        logonInfo.Database = "G6";

        bool sendOnSuccess = Configuration.GetValue<bool>("DgmNotifications:Enabled") && Configuration.GetValue<bool>("DgmNotifications:SendOnSuccess");
        var environment = Configuration["MySettings:Environment"];

        var cDigi = new DigiGFMController(Configuration, _digiLogger, _httpClientFactory, _dgmKoe)
        {
            KastVedFeil = true
        };

        HashSet<string> behandletFellesraad = new();

        // En feil hos én mottaker skal ikke hindre behandling av de andre.
        List<DgmStegException> feil = new();
        string steg = "";
        bool funnetKunde = false;

        SrcLogonInfo libm = OpprettEpostInfo();

        if (item.data.graveyardAuthorities != null && item.data.submissionId != "")
        {
            foreach (var lId in item.data.graveyardAuthorities)
            {
                try
                {
                    logonInfo.Fellesraad = lId;

                    if (environment != "prod")
                    {
                        logonInfo.Fellesraad = "3333";
                    }

                    SystemInfoExistItem itmS = new();
                    itmS.logonInfo = logonInfo;
                    itmS.fellesraad = logonInfo.Fellesraad;

                    json = JsonConvert.SerializeObject(itmS);
                    steg = "Systeminfo/Exist";
                    res = await ExecuteJsonG6("POST", "Systeminfo", "Exist", json, "");

                    if (res != "true" && res != "")
                        throw new DgmStegException(steg, "Uventet svar: " + res);

                    if (res == "")
                        _logger.LogInformation("NewFuneral {Id}: {Fellesraad} finnes ikke i G6 og hoppes over", id, logonInfo.Fellesraad);

                    if (res == "true")
                    {
                        funnetKunde = true;
                        locId = lId;

                        _logger.LogInformation("NewFuneral registreres hos " + logonInfo.Fellesraad);

                        loggStatusItem.Status = 1;
                        loggJson = JsonConvert.SerializeObject(loggStatusItem);
                        await LoggG6Async("UpdateLoggDGM", loggJson);

                        if (sendOnSuccess) await SendDgmNotification(libm, "DGM v2 - Newfuneral", "Newfuneral med id: " + item.data.submissionId);

                        if (item.data.submissionId != null && item.data.submissionId != "")
                        {
                            PetitionItem? itmP = new();

                            PetitionParameterItem itmPI = new();
                            itmPI.submissionId = item.data.submissionId;
                            itmPI.locationId = locId;
                            itmPI.syncronizId = "";

                            steg = "Hent begjæring fra DGM";
                            string result = await cDigi.getPetitionsItem(itmPI, id);

                            itmP = JsonConvert.DeserializeObject<PetitionItem>(result);


                            if (itmP != null && !string.IsNullOrWhiteSpace(itmP.stakeholderId))
                            {
                                loggStatusItem.Status = 2;
                                loggJson = JsonConvert.SerializeObject(loggStatusItem);
                                await LoggG6Async("UpdateLoggDGM", loggJson);

                                itmP.logonInfo = logonInfo;

                                steg = "Hent gravferd fra DGM";
                                FuneralItem? itmF = await cDigi.getFuneralV2Item(item.data.funeralId, locId, "", id);
                                itmP.funeral = itmF;
                                itmP.funeralHomeId = itmP.data.responsibilityStatement.funeralHomeId;
                                itmP.submissionId = item.data.submissionId;
                                itmP.funeralId = item.data.funeralId;

                                StakeholderAdressItem? itmSA = await HentAdresseAsync(cDigi, item.data.stakeholderId, locId, "", id);

                                steg = "Klargjør bestilling";

                                itmP.funeral.funeralResponsible.address = itmSA;

                                if (environment != "prod")
                                {

                                    itmP.data.responsibilityStatement.placeOfDeathLocationId = "3333";

                                    if (itmP.data.responsibilityStatement.cremation != null)
                                        itmP.data.responsibilityStatement.cremation.urnBurialLocationId = "3333";

                                    if (itmP.funeral.deceased.address != null)
                                        itmP.funeral.deceased.address.municipality = "3333";
                                }

                                json = JsonConvert.SerializeObject(itmP);

                                if (environment == "prod")
                                {

                                    loggItem.logonInfo = logonInfo;
                                    loggItem.Beskrivelse = json;
                                    loggItem.Program = "NewFuneral";
                                    loggItem.Av = "KipWeb5API";
                                    loggItem.LinkGuid = id;
                                    loggItem.TypeLogg = 200;

                                    loggJson = JsonConvert.SerializeObject(loggItem);
                                    await LoggG6Async("SetLoggDGM", loggJson);
                                }

                                steg = "Bestilling/SetAltInnBestillingV2";
                                string resBest = await ExecuteJsonG6("POST", "Bestilling", "SetAltInnBestillingV2", json, "");

                                _logger.LogInformation("Bestilling: " + resBest);

                                if (Guid.TryParse(resBest, out Guid bestillingGuid))
                                {
                                    // Gjelder meldingen flere fellesråd, vises det første her. Alle står i DGM_LOGG (type 201).
                                    if (behandletFellesraad.Count == 0)
                                        await SettBestillingAsync(loggGuid, bestillingGuid, krematorium: false);

                                    loggStatusItem.Status = 9;
                                    loggJson = JsonConvert.SerializeObject(loggStatusItem);
                                    await LoggG6Async("UpdateLoggDGM", loggJson);

                                    if (sendOnSuccess) await SendDgmNotification(libm, "DGM v2 - Newfuneral", "Newfuneral:  Id: " + item.data.submissionId + " er nå registrert i Bestilling med id : " + resBest);


                                    behandletFellesraad.Add(logonInfo.Fellesraad);
                                    await BekreftAsync(cDigi, item.data.submissionId, locId, "", id);
                                }
                                else
                                {
                                    throw new DgmStegException(steg, string.IsNullOrWhiteSpace(resBest) ? "Tomt svar i stedet for bestillings-GUID" : "Uventet svar: " + resBest);
                                }

                                if (environment == "prod")
                                {
                                    loggItem.logonInfo = logonInfo;
                                    if (resBest != null) loggItem.Beskrivelse = resBest;
                                    loggItem.Program = "NewFuneral";
                                    loggItem.Av = "KipWeb5API";
                                    loggItem.LinkGuid = id;
                                    loggItem.TypeLogg = 201;

                                    loggJson = JsonConvert.SerializeObject(loggItem);
                                    await LoggG6Async("SetLoggDGM", loggJson);
                                }

                            }
                            else
                            {
                                throw new DgmStegException("Hent begjæring fra DGM", "Begjæringen mangler stakeholderId");
                            }
                        }

                    }
                }
                catch (Exception ex)
                {
                    feil.Add(await RegistrerFeilAsync(ex, "Fellesråd " + lId, steg, loggStatusItem, item.data.submissionId));
                }
            }
        }

        if (item.data.crematoriumId != null && item.data.crematoriumId != "")
        {
            try
            {
                if (environment != "prod")
                {
                    item.data.crematoriumId = "3333";
                }

                SystemInfoExistItem itmS = new();
                itmS.logonInfo = logonInfo;
                itmS.orgNrKrematorium = item.data.crematoriumId;

                json = JsonConvert.SerializeObject(itmS);
                steg = "Systeminfo/KrematoriumExist";
                res = await ExecuteJsonG6("POST", "Systeminfo", "KrematoriumExist", json, "");

                if (res != "")
                {
                    funnetKunde = true;
                    locId = res.Trim();

                    _logger.LogInformation("NewFuneral registreres for krematorium: " + itmS.orgNrKrematorium);

                    bool alleredeLagret = behandletFellesraad.Contains(locId);

                    if (!alleredeLagret)
                    {
                        if (item.data.submissionId != null && item.data.submissionId != "")
                        {

                            loggStatusItem.Status = 10;
                            loggJson = JsonConvert.SerializeObject(loggStatusItem);
                            await LoggG6Async("UpdateLoggDGM", loggJson);

                            SrcSendMailItems embm = new();
                            embm.subject = "DGM v2 - Newfuneral - Krematorium";
                            embm.mailTo = "eaa@churchdesk.com;";
                            embm.body = "Newfuneral med id: " + item.data.submissionId;
                            await SendMailTrygtAsync(libm, embm);

                            PetitionItem? itmP = new();

                            PetitionParameterItem itmPI = new();
                            itmPI.submissionId = item.data.submissionId;
                            itmPI.locationId = "";
                            itmPI.syncronizId = item.data.crematoriumId;

                            steg = "Hent begjæring fra DGM";
                            string result = await cDigi.getPetitionsItem(itmPI, id);

                            itmP = JsonConvert.DeserializeObject<PetitionItem>(result);


                            if (itmP != null && itmP.stakeholderId.Length > 0)
                            {
                                itmP.logonInfo = logonInfo;

                                steg = "Hent gravferd fra DGM";
                                FuneralItem? itmF = await cDigi.getFuneralV2Item(item.data.funeralId, locId, "", id);
                                itmP.funeral = itmF;
                                itmP.funeralHomeId = item.data.funeralHomeId;
                                itmP.submissionId = item.data.submissionId;
                                itmP.funeralId = item.data.funeralId;


                                StakeholderAdressItem? itmSA = await HentAdresseAsync(cDigi, item.data.stakeholderId, "", item.data.crematoriumId, id);

                                steg = "Klargjør bestilling";

                                itmP.funeral.funeralResponsible.address = itmSA;

                                if (environment != "prod")
                                {

                                    itmP.data.responsibilityStatement.placeOfDeathLocationId = "3333";

                                    if (itmP.data.responsibilityStatement.cremation != null)
                                        itmP.data.responsibilityStatement.cremation.urnBurialLocationId = "3333";

                                    if (itmP.funeral.deceased.address != null)
                                        itmP.funeral.deceased.address.municipality = "3333";
                                }

                                itmP.logonInfo.Fellesraad = locId;

                                json = JsonConvert.SerializeObject(itmP);

                                if (environment == "prod")
                                {

                                    loggItem.logonInfo = logonInfo;
                                    loggItem.Beskrivelse = json;
                                    loggItem.Program = "NewFuneral";
                                    loggItem.Av = "KipWeb5API";
                                    loggItem.LinkGuid = id;
                                    loggItem.TypeLogg = 300;

                                    loggJson = JsonConvert.SerializeObject(loggItem);
                                    await LoggG6Async("SetLoggDGM", loggJson);
                                }


                                steg = "Bestilling/SetAltInnBestillingV2";
                                string resBest = await ExecuteJsonG6("POST", "Bestilling", "SetAltInnBestillingV2", json, "");

                                _logger.LogInformation("Bestilling: " + resBest);

                                if (Guid.TryParse(resBest, out Guid bestillingGuid))
                                {
                                    await SettBestillingAsync(loggGuid, bestillingGuid, krematorium: true);

                                    await BekreftAsync(cDigi, item.data.submissionId, "", item.data.crematoriumId, id);
                                }
                                else
                                {
                                    throw new DgmStegException(steg, string.IsNullOrWhiteSpace(resBest) ? "Tomt svar i stedet for bestillings-GUID" : "Uventet svar: " + resBest);
                                }

                                if (environment == "prod")
                                {
                                    loggItem.logonInfo = logonInfo;
                                    if (resBest != null) loggItem.Beskrivelse = resBest;
                                    loggItem.Program = "NewFuneral";
                                    loggItem.Av = "KipWeb5API";
                                    loggItem.LinkGuid = id;
                                    loggItem.TypeLogg = 201;

                                    loggJson = JsonConvert.SerializeObject(loggItem);
                                    await LoggG6Async("SetLoggDGM", loggJson);
                                }

                            }
                            else
                            {
                                throw new DgmStegException("Hent begjæring fra DGM", "Begjæringen mangler stakeholderId");
                            }
                        }
                    }
                    else if (item.data.submissionId != null && item.data.submissionId != "")
                    {
                        await BekreftAsync(cDigi, item.data.submissionId, "", item.data.crematoriumId, id);
                    }
                }
            }
            catch (Exception ex)
            {
                feil.Add(await RegistrerFeilAsync(ex, "Krematorium " + item.data.crematoriumId, steg, loggStatusItem, item.data.submissionId));
            }
        }

        if (feil.Count > 0)
            throw new DgmStegException(
                string.Join(", ", feil.Select(f => f.Steg).Distinct()),
                string.Join(Environment.NewLine, feil.Select(f => f.Message)),
                feil[0]);

        // Uten submissionId er ikke fellesrådene sjekket, og da vet vi ikke om meldingen gjelder en kunde.
        bool mottakereSjekket = !string.IsNullOrEmpty(item.data.submissionId)
            && (item.data.graveyardAuthorities?.Length > 0 || !string.IsNullOrEmpty(item.data.crematoriumId));

        if (mottakereSjekket && !funnetKunde)
        {
            _logger.LogInformation("NewFuneral {Id} gjelder ingen av våre kunder", id);
            return IDgmRegistrering.IkkeKunde;
        }

        return 200;
    }

    /// <summary>Logger feilen for én mottaker og returnerer den med steg og mottaker.</summary>
    private async Task<DgmStegException> RegistrerFeilAsync(
        Exception ex, string mottaker, string steg, LoggItem loggStatusItem, string? submissionId)
    {
        var stegFeil = ex as DgmStegException;
        var feil = new DgmStegException(
            stegFeil?.Steg ?? steg,
            $"[{mottaker}] " + (stegFeil?.Message ?? $"{ex.GetType().Name}: {ex.Message}"),
            ex, stegFeil?.HttpStatus);

        _logger.LogError(ex, "NewFuneral {SubmissionId} feilet for {Mottaker} i {Steg}", submissionId, mottaker, feil.Steg);

        loggStatusItem.Status = feil.HttpStatus == 404 ? 98 : 99;
        await LoggG6Async("UpdateLoggDGM", JsonConvert.SerializeObject(loggStatusItem));

        return feil;
    }

    /// <summary>Bestillingen er allerede lagret, så en feil her logges uten å stoppe jobben.</summary>
    private async Task BekreftAsync(DigiGFMController cDigi, string submissionId, string locationId, string syncronizId, string id)
    {
        try
        {
            await cDigi.postPetitionsConfirm(submissionId, locationId, syncronizId, id);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Bestillingen er lagret, men bekreftelse til DGM feilet for {SubmissionId}", submissionId);

            await LoggG6Async("SetLoggDGM", JsonConvert.SerializeObject(new LoggItem
            {
                Beskrivelse = "Bekreftelse til DGM feilet: " + ex.Message,
                Program = "NewFuneralV2",
                Av = "KipWeb5API",
                LinkGuid = id,
                TypeLogg = 115
            }));
        }
    }

    /// <summary>Adressen er ikke påkrevd. Mangler den, registreres bestillingen uten.</summary>
    private async Task<StakeholderAdressItem> HentAdresseAsync(DigiGFMController cDigi, string stakeholderId, string locationId, string syncronizId, string id)
    {
        try
        {
            return await cDigi.getStakeholdersV2Item(stakeholderId, locationId, syncronizId);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Kunne ikke hente adresse for NewFuneral {Id}", id);
            return new StakeholderAdressItem();
        }
    }

    /// <summary>Knytter meldingen i DGM_KO til bestillingen, slik at den kan spores.</summary>
    private Task SettBestillingAsync(string loggGuid, Guid bestillingGuid, bool krematorium) =>
        LoggG6Async("SetDgmBestilling", JsonConvert.SerializeObject(new { loggGuid, bestillingGuid, krematorium }));

    /// <summary>Logging til G6 skal aldri stoppe registreringen.</summary>
    private async Task LoggG6Async(string function, string json)
    {
        try
        {
            var svar = await ExecuteJsonG6("POST", "Funksjoner", function, json, "");

            // Endepunktet svarer HTTP 200 med response 402 når lagringen feiler.
            if (JsonConvert.DeserializeObject<LoggResponse>(svar)?.Response != 200)
                _logger.LogWarning("{Function} lagret ikke loggen: {Svar}", function, svar);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "{Function} feilet", function);
        }
    }

    private static SrcLogonInfo OpprettEpostInfo()
    {
        SrcLogonInfo libm = new();
        libm.BrukerId = "support";
        libm.Passord = "Morten09gutt";
        libm.Server = "OfficeDb.Kirkedata.no";
        libm.Database = "G6";

        libm.AktivFellesraad = "3333";
        libm.EPostAdresse = "9001.gravplassmyndighet@kirkedata.no";
        libm.EPostPassord = "m03raswebo$pu7Up_ec7";

        return libm;
    }

    public Task<bool> SendFeilvarselAsync(string emne, string html) =>
        SendMailTrygtAsync(OpprettEpostInfo(), new SrcSendMailItems
        {
            subject = emne,
            mailTo = Configuration["DgmNotifications:Recipient"],
            body = html
        });

    /// <summary>E-postvarsler skal aldri stoppe registreringen. Returnerer false hvis e-posten ikke ble sendt.</summary>
    private async Task<bool> SendMailTrygtAsync(SrcLogonInfo logonInfo, SrcSendMailItems mail)
    {
        try
        {
            var svar = (await kw.SendEPostAsync(logonInfo, mail))?.Body?.SendEPostResult;

            if (svar != null && !svar.Result && !string.IsNullOrWhiteSpace(svar.ErrorText))
            {
                _logger.LogWarning("E-postvarsel ble ikke sendt: {Emne}: {Feil}", mail.subject, svar.ErrorText);
                return false;
            }

            return true;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "E-postvarsel feilet: {Emne}", mail.subject);
            return false;
        }
    }

    private async Task SendDgmNotification(SrcLogonInfo logonInfo, string subject, string message)
    {
        if (!Configuration.GetValue<bool>(
            "DgmNotifications:Enabled"))
            return;

        var mail = new SrcSendMailItems
        {
            subject = subject,
            mailTo = Configuration[
                "DgmNotifications:Recipient"],
            body = message
        };

        await SendMailTrygtAsync(logonInfo, mail);
    }


    public async Task<string> ExecuteJsonG6(string type, string service, string function, string json, string? parameters, CancellationToken cancellationToken = default)
    {
        var baseUrl = Configuration["MySettings:WebApiServiceUrl"];

        if (string.IsNullOrWhiteSpace(baseUrl))
        {
            throw new InvalidOperationException(
                "MySettings:WebApiServiceUrl er ikke konfigurert.");
        }

        var url = $"{baseUrl.TrimEnd('/')}/{service}/{function}";

        if (!string.IsNullOrEmpty(parameters))
            url += "?" + parameters;

        using var request = new HttpRequestMessage(new HttpMethod(type), url);

        if (request.Method == HttpMethod.Post)
        {
            request.Content = new StringContent(
                json, Encoding.UTF8, "application/json");
        }

        try
        {
            using var client = _httpClientFactory.CreateClient();
            using var response = await client.SendAsync(request, cancellationToken);
            var svar = await response.Content.ReadAsStringAsync(cancellationToken);

            if (!response.IsSuccessStatusCode)
                throw DgmStegException.FraHttp($"{service}/{function}", (int)response.StatusCode, svar);

            return svar;
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new DgmStegException($"{service}/{function}", "Tidsavbrudd. Kallet kan likevel ha blitt utført.", ex);
        }
        catch (HttpRequestException ex)
        {
            throw new DgmStegException($"{service}/{function}", ex.Message, ex);
        }
    }

}