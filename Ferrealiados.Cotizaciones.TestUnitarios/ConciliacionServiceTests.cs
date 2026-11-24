using Ferrealiados.Cotizaciones.Modelo;
using Ferrealiados.Cotizaciones.Negocio.Conciliacion;
using Ferrealiados.Cotizaciones.Negocio.DTOs;
using Ferrealiados.Cotizaciones.Negocio.Servicios;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ferrealiados.Cotizaciones.TestUnitarios;

public class ConciliacionServiceTests
{
    private static readonly DateOnly Hoy = new(2026, 10, 30);

    private static AppDbContext CrearContexto()
    {
        var opciones = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        return new AppDbContext(opciones);
    }

    private static ConciliacionService CrearServicio(AppDbContext db)
        => new(db, new TiempoFijo(Hoy.ToDateTime(TimeOnly.MinValue)));

    private static FacturaXmlEntradaDto Xml(string numero = "FE5611847", string fecha = "2026-10-21")
        => new(LectorFacturaElectronicaTests.AttachedDocument(LectorFacturaElectronicaTests.Invoice(numero: numero, fecha: fecha)),
            "ad.xml", "890900652;INVESA S.A;FE5611847;01", null);

    private static OrdenCompraEntradaDto Oc(int idAsiento, int numero, decimal cantidad, decimal valorUnitario, bool anulada = false,
        DateOnly? fecha = null)
        => new(idAsiento, numero, fecha ?? new DateOnly(2026, 10, 20), "890.900.652", "INVESA S.A", anulada,
            [new OrdenCompraRenglonEntradaDto("COD-22451", "INVECRYL 500 X 750 GR", cantidad, valorUnitario, 19m)]);

    [Fact]
    public async Task RegistrarFacturas_MismoCufeDosVeces_SoloGuardaUna()
    {
        using var db = CrearContexto();
        var servicio = CrearServicio(db);

        var primera = await servicio.RegistrarFacturasAsync([Xml(), Xml()]);
        var segunda = await servicio.RegistrarFacturasAsync([Xml()]);

        Assert.Equal(new RegistroFacturasResultadoDto(1, 1, 0), primera);
        Assert.Equal(new RegistroFacturasResultadoDto(0, 1, 0), segunda);
        Assert.Equal(1, await db.FacturasProveedor.CountAsync());
    }

    [Fact]
    public async Task RecalcularTotales_ReleeElXmlUnaSolaVezYCorrigeLoGuardado()
    {
        using var db = CrearContexto();
        var servicio = CrearServicio(db);
        // Factura de agua sin IVA: renglones 119.000, base gravable 0.
        var agua = LectorFacturaElectronicaTests.Invoice(numero: "AG1", lineExtension: 119000m, taxExclusive: 0m, iva: 0m,
            payable: 119000m, descuentoGlobal: null);
        await servicio.RegistrarFacturasAsync([
            new FacturaXmlEntradaDto(LectorFacturaElectronicaTests.AttachedDocument(agua), "ag.xml", null, null), Xml()]);
        // Simula lo que guardó la versión anterior del lector.
        var guardada = await db.FacturasProveedor.SingleAsync(f => f.Numero == "AG1");
        guardada.Subtotal = 0m;
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var primera = await servicio.RecalcularTotalesSiHaceFaltaAsync();
        var segunda = await servicio.RecalcularTotalesSiHaceFaltaAsync();

        Assert.NotNull(primera);
        Assert.Equal((2, 1, 1, 0), (primera.Revisadas, primera.Iguales, primera.Suben, primera.Bajan));
        Assert.Null(segunda);
        Assert.Equal(119000m, (await db.FacturasProveedor.SingleAsync(f => f.Numero == "AG1")).Subtotal);
        Assert.Equal(75000m, (await db.FacturasProveedor.SingleAsync(f => f.Numero == "FE5611847")).Subtotal);
    }

    [Fact]
    public async Task RecalcularTotales_SiElSubtotalBaja_LoReporta()
    {
        using var db = CrearContexto();
        var servicio = CrearServicio(db);
        await servicio.RegistrarFacturasAsync([Xml()]);
        var guardada = await db.FacturasProveedor.SingleAsync();
        guardada.Subtotal = 80000m;
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var r = await servicio.RecalcularTotalesSiHaceFaltaAsync();

        var bajada = Assert.Single(r!.Bajadas);
        Assert.Equal((80000m, 75000m), (bajada.SubtotalAntes, bajada.SubtotalDespues));
    }

    [Fact]
    public async Task RegistrarFacturas_XmlInvalido_CuentaComoNoReconocida()
    {
        using var db = CrearContexto();

        var resultado = await CrearServicio(db).RegistrarFacturasAsync([new FacturaXmlEntradaDto("esto no es xml", null, null, null)]);

        Assert.Equal(new RegistroFacturasResultadoDto(0, 0, 1), resultado);
    }

    [Fact]
    public async Task SincronizarOrdenes_CalculaSubtotalConCantidadPorValorUnitarioEIva()
    {
        using var db = CrearContexto();

        await CrearServicio(db).SincronizarOrdenesAsync([Oc(7830, 1332, 10m, 7500m)]);

        var oc = await db.OrdenesCompraWorldOffice.SingleAsync();
        Assert.Equal(75000m, oc.Subtotal);
        Assert.Equal(14250m, oc.Iva);
        Assert.Equal("890900652", oc.NitProveedor);
    }

    [Fact]
    public async Task SincronizarOrdenes_OcYaExistente_ReemplazaRenglonesSinDuplicar()
    {
        using var db = CrearContexto();
        var servicio = CrearServicio(db);

        await servicio.SincronizarOrdenesAsync([Oc(7830, 1332, 10m, 7500m)]);
        var resultado = await servicio.SincronizarOrdenesAsync([Oc(7830, 1332, 8m, 7500m)]);

        Assert.Equal(new SincronizacionOrdenesResultadoDto(0, 1), resultado);
        var oc = await db.OrdenesCompraWorldOffice.Include(o => o.Renglones).SingleAsync();
        Assert.Single(oc.Renglones);
        Assert.Equal(60000m, oc.Subtotal);
    }

    // El Sincronizador manda las mismas ~1000 OC cada 10 minutos: si no cambiaron no se reescribe
    // nada (antes se borraban y reinsertaban todos los renglones y el log de SQL llegó a 19 GB).
    [Fact]
    public async Task SincronizarOrdenes_SinCambios_NoReescribeNada()
    {
        using var db = CrearContexto();
        var servicio = CrearServicio(db);
        await servicio.SincronizarOrdenesAsync([Oc(7830, 1332, 10m, 7500m), Oc(7831, 1333, 2m, 1000m)]);
        var idsRenglones = await db.OrdenCompraWorldOfficeRenglones.OrderBy(r => r.Id).Select(r => r.Id).ToListAsync();

        var resultado = await servicio.SincronizarOrdenesAsync([Oc(7830, 1332, 10m, 7500m), Oc(7831, 1333, 2m, 1000m)]);

        Assert.Equal(new SincronizacionOrdenesResultadoDto(0, 0), resultado);
        Assert.Equal(idsRenglones, await db.OrdenCompraWorldOfficeRenglones.OrderBy(r => r.Id).Select(r => r.Id).ToListAsync());
    }

    [Fact]
    public async Task SincronizarOrdenes_SoloCambiaElEncabezado_ActualizaSinTocarRenglones()
    {
        using var db = CrearContexto();
        var servicio = CrearServicio(db);
        await servicio.SincronizarOrdenesAsync([Oc(7830, 1332, 10m, 7500m)]);
        var idRenglon = (await db.OrdenCompraWorldOfficeRenglones.SingleAsync()).Id;

        var resultado = await servicio.SincronizarOrdenesAsync([Oc(7830, 1332, 10m, 7500m, anulada: true)]);

        Assert.Equal(new SincronizacionOrdenesResultadoDto(0, 1), resultado);
        Assert.True((await db.OrdenesCompraWorldOffice.SingleAsync()).Anulada);
        Assert.Equal(idRenglon, (await db.OrdenCompraWorldOfficeRenglones.SingleAsync()).Id);
    }

    [Fact]
    public async Task SincronizarOrdenes_GuardaLaHoraDeLaUltimaSincronizacionAunqueNadaCambie()
    {
        using var db = CrearContexto();
        await CrearServicio(db).SincronizarOrdenesAsync([Oc(7830, 1332, 10m, 7500m)]);

        var manana = new ConciliacionService(db, new TiempoFijo(Hoy.AddDays(1).ToDateTime(TimeOnly.MinValue)));
        await manana.SincronizarOrdenesAsync([Oc(7830, 1332, 10m, 7500m)]);
        var conciliacion = await manana.ConciliarAsync(Hoy.AddDays(-30), Hoy);

        Assert.Equal(Hoy.AddDays(1).ToDateTime(TimeOnly.MinValue), conciliacion.UltimaSincronizacionOrdenes);
    }

    [Fact]
    public async Task SincronizarFacturasCompra_SinCambios_NoCuentaActualizadas()
    {
        using var db = CrearContexto();
        var servicio = CrearServicio(db);
        var desde = new DateOnly(2026, 6, 1);
        await servicio.SincronizarFacturasCompraAsync(new(desde, [Fc(1, 10, "1332")]));

        var resultado = await servicio.SincronizarFacturasCompraAsync(new(desde, [Fc(1, 10, "1332")]));

        Assert.Equal(new SincronizacionFacturasCompraResultadoDto(0, 0, 0), resultado);
    }

    [Fact]
    public async Task Conciliar_FacturaYOcIguales_Cuadra()
    {
        using var db = CrearContexto();
        var servicio = CrearServicio(db);
        await servicio.RegistrarFacturasAsync([Xml()]);
        await servicio.SincronizarOrdenesAsync([Oc(7830, 1332, 10m, 7500m)]);

        var conciliacion = await servicio.ConciliarAsync(Hoy.AddDays(-30), Hoy);

        var factura = Assert.Single(conciliacion.Facturas);
        Assert.Equal(EstadoConciliacion.Cuadra, factura.Estado);
        Assert.Equal(1332, factura.OrdenCompraNumero);
        Assert.Equal(1, conciliacion.Resumen.Cuadran);
        Assert.Empty(conciliacion.OrdenesPendientes);
    }

    [Fact]
    public async Task Conciliar_OcAnulada_NoSeUsa()
    {
        using var db = CrearContexto();
        var servicio = CrearServicio(db);
        await servicio.RegistrarFacturasAsync([Xml()]);
        await servicio.SincronizarOrdenesAsync([Oc(7830, 1332, 10m, 7500m, anulada: true)]);

        var conciliacion = await servicio.ConciliarAsync(Hoy.AddDays(-30), Hoy);

        Assert.Equal(EstadoConciliacion.SinOrdenCompra, conciliacion.Facturas[0].Estado);
    }

    [Fact]
    public async Task Conciliar_OcSinFacturaAnteriorAlRango_NoSeMuestraComoPendiente()
    {
        using var db = CrearContexto();
        var servicio = CrearServicio(db);
        await servicio.SincronizarOrdenesAsync([
            Oc(7001, 1100, 10m, 7500m, fecha: new DateOnly(2026, 9, 15)),
            Oc(7002, 1101, 10m, 7500m, fecha: new DateOnly(2026, 10, 15))
        ]);

        var conciliacion = await servicio.ConciliarAsync(new DateOnly(2026, 10, 1), Hoy);

        Assert.Equal(1101, Assert.Single(conciliacion.OrdenesPendientes).Numero);
    }

    private static FacturaCompraEntradaDto Fc(int idAsiento, int numero, string? referencia, string nit = "890.900.652",
        DateOnly? fecha = null)
        => new(idAsiento, numero, fecha ?? new DateOnly(2026, 10, 22), nit, "INVESA S.A", "FE999", referencia, false);

    [Fact]
    public async Task SincronizarFacturasCompra_ReemplazaLaVentanaYBorraLasQueYaNoVienen()
    {
        using var db = CrearContexto();
        var servicio = CrearServicio(db);
        var desde = new DateOnly(2026, 6, 1);
        await servicio.SincronizarFacturasCompraAsync(new(desde, [Fc(1, 10, "1332"), Fc(2, 11, "1333")]));

        var resultado = await servicio.SincronizarFacturasCompraAsync(new(desde, [Fc(1, 10, "1332-1334")]));

        Assert.Equal(new SincronizacionFacturasCompraResultadoDto(0, 1, 1), resultado);
        var fc = Assert.Single(await db.FacturasCompraWorldOffice.ToListAsync());
        Assert.Equal("1332-1334", fc.ReferenciaOrdenes);
        Assert.Equal("890900652", fc.NitProveedor);
    }

    [Fact]
    public async Task Conciliar_OcCitadaEnFcSinXml_VaAFacturadasSinXmlYNoAPendientes()
    {
        using var db = CrearContexto();
        var servicio = CrearServicio(db);
        await servicio.SincronizarOrdenesAsync([Oc(7001, 1332, 10m, 7500m), Oc(7002, 1333, 1m, 5000m)]);
        await servicio.SincronizarFacturasCompraAsync(new(new DateOnly(2026, 6, 1), [Fc(1, 1069, "1332-1120")]));

        var conciliacion = await servicio.ConciliarAsync(new DateOnly(2026, 10, 1), Hoy);

        var facturada = Assert.Single(conciliacion.OrdenesFacturadasSinXml);
        Assert.Equal((1332, 1069), (facturada.Numero, facturada.FacturaCompraNumero));
        Assert.Equal(1333, Assert.Single(conciliacion.OrdenesPendientes).Numero);
        Assert.Equal(1120, Assert.Single(conciliacion.ReferenciasInvalidas).OrdenCitada);
        Assert.Equal((1, 1, 1), (conciliacion.Resumen.OrdenesPendientes, conciliacion.Resumen.OrdenesFacturadasSinXml,
            conciliacion.Resumen.ReferenciasInvalidas));
    }

    [Fact]
    public async Task ObtenerDetalle_TraeRenglonesDeFacturaYOc()
    {
        using var db = CrearContexto();
        var servicio = CrearServicio(db);
        await servicio.RegistrarFacturasAsync([Xml()]);
        await servicio.SincronizarOrdenesAsync([Oc(7830, 1332, 10m, 7500m)]);
        var id = (await db.FacturasProveedor.SingleAsync()).Id;

        var detalle = await servicio.ObtenerDetalleAsync(id);

        Assert.NotNull(detalle);
        Assert.Single(detalle.RenglonesFactura);
        Assert.Equal("INVECRYL 500 X 750 GR", Assert.Single(detalle.RenglonesOrdenCompra).Descripcion);
    }

    [Fact]
    public async Task ObservacionesOrden_HistorialYMarcaNoRequiereFactura_SinSacarLaOcDeLaLista()
    {
        using var db = CrearContexto();
        var servicio = CrearServicio(db);
        await servicio.SincronizarOrdenesAsync([Oc(7830, 1332, 10m, 7500m)]);

        await servicio.AgregarObservacionOrdenAsync(7830, new NuevaObservacionOrdenDto("  El proveedor no ha enviado la factura  "), "ana@x.com", "Ana");
        await servicio.AgregarObservacionOrdenAsync(7830,
            new NuevaObservacionOrdenDto("Devolución total, no se factura", AccionObservacionOrden.MarcarNoRequiereFactura), "ana@x.com", "Ana");

        var conciliacion = await servicio.ConciliarAsync(Hoy.AddDays(-30), Hoy);
        var oc = Assert.Single(conciliacion.OrdenesPendientes); // sigue en la lista
        Assert.Equal(7830, oc.IdAsientoContable);
        Assert.Equal(2, oc.Observaciones);
        Assert.True(oc.NoRequiereFactura);
        Assert.Equal("Devolución total, no se factura", oc.UltimaObservacion);

        var detalle = await servicio.AgregarObservacionOrdenAsync(7830,
            new NuevaObservacionOrdenDto("Sí llegó la factura física", AccionObservacionOrden.QuitarMarcaNoRequiereFactura), "luis@x.com", "Luis");
        Assert.False(detalle!.NoRequiereFactura);
        Assert.Equal(["QuitaMarcaNoRequiereFactura", "MarcaNoRequiereFactura", "Observacion"], detalle.Historial.Select(h => h.Tipo));
        Assert.Equal("El proveedor no ha enviado la factura", detalle.Historial[2].Texto);
    }

    [Fact]
    public async Task ObservacionesOrden_SinTextoOMarcaRepetida_Rechaza()
    {
        using var db = CrearContexto();
        var servicio = CrearServicio(db);
        await servicio.SincronizarOrdenesAsync([Oc(7830, 1332, 10m, 7500m)]);

        await Assert.ThrowsAsync<ArgumentException>(() => servicio.AgregarObservacionOrdenAsync(7830, new NuevaObservacionOrdenDto("  "), "a", "A"));
        await Assert.ThrowsAsync<ArgumentException>(() => servicio.AgregarObservacionOrdenAsync(7830,
            new NuevaObservacionOrdenDto("x", AccionObservacionOrden.QuitarMarcaNoRequiereFactura), "a", "A"));
        Assert.Null(await servicio.AgregarObservacionOrdenAsync(9999, new NuevaObservacionOrdenDto("x"), "a", "A"));
    }

    private sealed class TiempoFijo(DateTime ahora) : TimeProvider
    {
        private readonly DateTimeOffset _ahora = new(ahora, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => _ahora;
    }
}
