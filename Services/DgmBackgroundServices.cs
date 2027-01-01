using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

public sealed class DgmBackgroundService : BackgroundService
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<DgmBackgroundService> _logger;

    public DgmBackgroundService(
        IServiceScopeFactory scopeFactory,
        ILogger<DgmBackgroundService> logger)
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var nesteVarsling = DateTime.UtcNow;

        while (!stoppingToken.IsCancellationRequested)
        {
            if (DateTime.UtcNow >= nesteVarsling)
            {
                nesteVarsling = DateTime.UtcNow.AddMinutes(1);
                await SendVentendeAsync(stoppingToken);
                await VarsleAsync(stoppingToken);
            }

            try
            {
                await using var scope = _scopeFactory.CreateAsyncScope();
                var behandling = scope.ServiceProvider
                    .GetRequiredService<DgmBehandling>();

                if (await behandling.BehandleNesteAsync(stoppingToken))
                    continue;
            }
            catch (OperationCanceledException)
                when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Feil i bakgrunnsbehandling av DGM");
            }

            try
            {
                await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
            }
            catch (OperationCanceledException)
                when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
        }
    }

    private async Task SendVentendeAsync(CancellationToken stoppingToken)
    {
        try
        {
            await using var scope = _scopeFactory.CreateAsyncScope();
            var tjenester = scope.ServiceProvider;
            await tjenester.GetRequiredService<DgmMottakslager>().SendVentendeAsync(
                tjenester.GetRequiredService<DgmKoeKlient>(), tjenester.GetRequiredService<IDgmEpost>(), stoppingToken);
        }
        catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
        {
            _logger.LogError(ex, "Feil ved innlegging av DGM-meldinger fra disk");
        }
        catch (OperationCanceledException)
        {
            // Tjenesten stoppes.
        }
    }

    // Feil i varslingen skal ikke stoppe køen.
    private async Task VarsleAsync(CancellationToken stoppingToken)
    {
        try
        {
            await using var scope = _scopeFactory.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<DgmFeilvarsel>().VarsleAsync(stoppingToken);
        }
        catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
        {
            _logger.LogError(ex, "Feil i varsling om DGM-jobber");
        }
        catch (OperationCanceledException)
        {
            // Tjenesten stoppes.
        }
    }
}
