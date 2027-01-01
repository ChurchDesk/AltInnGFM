var builder = WebApplication.CreateBuilder(args);

// Add services to the container.

builder.Services.AddControllers();
// Learn more about configuring Swagger/OpenAPI at https://aka.ms/aspnetcore/swashbuckle
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen();

builder.Logging.AddEventLog(settings =>
{
    settings.LogName = "Kirkedata Office";
    settings.SourceName = "DGM";
});

builder.Logging.AddFilter<
    Microsoft.Extensions.Logging.EventLog.EventLogLoggerProvider>(
    level => level >= LogLevel.Information);

// Køen spørres hvert 5. sekund. Uten dette fyller vellykkede kall loggen og skyver ut feilene.
builder.Logging.AddFilter<
    Microsoft.Extensions.Logging.EventLog.EventLogLoggerProvider>(
    "System.Net.Http.HttpClient", LogLevel.Warning);

builder.Services.AddHttpClient<DgmKoeKlient>(client =>
{
    string url = builder.Configuration["MySettings:WebApiServiceUrl"]
        ?? throw new InvalidOperationException("G6 URL mangler.");
    client.BaseAddress = new Uri(url.TrimEnd('/') + "/");
});
builder.Services.AddScoped<IDgmRegistrering, DgmRegistrering>();
builder.Services.AddScoped<IDgmEpost, DgmRegistrering>();
builder.Services.AddScoped<DgmBehandling>();
builder.Services.AddScoped<DgmFeilvarsel>();
builder.Services.AddSingleton<DgmMottakslager>();
builder.Services.AddHostedService<DgmBackgroundService>();

builder.Services.AddHttpClient<MedarbeiderKoeKlient>(client =>
{
    string url = builder.Configuration["MySettings:WebApiServiceUrl"]
        ?? throw new InvalidOperationException("G6 URL mangler.");
    client.BaseAddress = new Uri(url.TrimEnd('/') + "/");
});
builder.Services.AddScoped<MedarbeiderFeilvarsel>();
builder.Services.AddHostedService<MedarbeiderBackgroundService>();

var app = builder.Build();

// Configure the HTTP request pipeline.

    app.UseSwagger();
    app.UseSwaggerUI();

app.UseHttpsRedirection();

app.UseAuthorization();

app.MapControllers();

app.Logger.LogInformation("DMG API starter opp");

app.Run();
