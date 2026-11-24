using Ferrealiados.Cotizaciones.Negocio.Interfaces;

namespace Ferrealiados.Cotizaciones.Api.Servicios;

// Una vez al arrancar: si cambió la forma de leer los totales del XML, corrige las facturas ya
// guardadas. Si falla solo deja una advertencia; lo reintenta en el siguiente arranque.
public sealed class RecalculoTotalesConciliacionAlArrancar(
    IServiceScopeFactory scopes, ILogger<RecalculoTotalesConciliacionAlArrancar> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            using var scope = scopes.CreateScope();
            var servicio = scope.ServiceProvider.GetRequiredService<IConciliacionService>();
            var r = await servicio.RecalcularTotalesSiHaceFaltaAsync(stoppingToken);
            if (r is null)
            {
                log.LogInformation("Conciliación: totales de facturas ya al día con la versión de lectura del XML.");
                return;
            }

            log.LogInformation(
                "Conciliación: totales releídos del XML (versión {Anterior} -> {Nueva}). Revisadas {Revisadas}, iguales {Iguales}, suben {Suben}, bajan {Bajan}, ilegibles {Ilegibles}.",
                r.VersionAnterior, r.VersionNueva, r.Revisadas, r.Iguales, r.Suben, r.Bajan, r.Ilegibles);
            foreach (var b in r.Bajadas)
                log.LogWarning("Conciliación: subtotal BAJÓ en factura {Numero} de {Nombre} ({Nit}), id {Id}: {Antes} -> {Despues}. Revisar a mano.",
                    b.Numero, b.NombreEmisor, b.NitEmisor, b.Id, b.SubtotalAntes, b.SubtotalDespues);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            log.LogWarning(ex, "Conciliación: no se pudieron recalcular los totales de las facturas; se reintenta en el próximo arranque.");
        }
    }
}
