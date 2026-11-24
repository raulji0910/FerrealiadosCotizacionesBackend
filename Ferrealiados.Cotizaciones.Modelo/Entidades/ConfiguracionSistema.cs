using System.ComponentModel.DataAnnotations;

namespace Ferrealiados.Cotizaciones.Modelo.Entidades;

public class ConfiguracionSistema
{
    public int Id { get; set; }

    [MaxLength(100)]
    public required string Clave { get; set; }

    [MaxLength(500)]
    public required string Valor { get; set; }

    [MaxLength(500)]
    public string? Descripcion { get; set; }
}

public static class ClavesConfiguracion
{
    public const string MesesVigenciaPrecio = "MESES_VIGENCIA_PRECIO";

    // Hora UTC (ISO 8601) de la última vez que el Sincronizador subió las OC de World Office. Se
    // guarda aparte porque las OC que no cambiaron ya no se reescriben en cada corrida.
    public const string UltimaSincronizacionOrdenes = "CONCILIACION_ULTIMA_SINCRONIZACION_OC";

    // Hora UTC (ISO 8601) de la última vez que el Sincronizador subió la cartera de clientes: es la
    // "fecha de corte" que se muestra en la pantalla y en el correo.
    public const string UltimaSincronizacionCartera = "CARTERA_ULTIMA_SINCRONIZACION";

    // Versión de LectorFacturaElectronica con la que se calcularon Subtotal/IVA/Total de las facturas
    // guardadas. Si el código trae una mayor, al arrancar la API se relee el XML de todas.
    public const string VersionLecturaXml = "CONCILIACION_VERSION_LECTURA_XML";
}
