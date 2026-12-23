using System.Globalization;

namespace Panaderia.Services.Implementations;

// Intervalo único, en fechas de Argentina. El día de reapertura ya se puede comprar.
public sealed record PausaTienda(DateOnly Desde, DateOnly Reapertura)
{
    public static readonly PausaTienda FinDeAnio2026 = new(new(2026, 12, 23), new(2027, 1, 4));
    private static readonly TimeZoneInfo Zona = TimeZoneInfo.FindSystemTimeZoneById("America/Argentina/Buenos_Aires");

    public string? Aviso(DateTimeOffset ahora)
    {
        var hoy = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(ahora, Zona).DateTime);
        if (hoy < Desde || hoy >= Reapertura) return null;

        var fecha = Reapertura.ToString("dddd d 'de' MMMM", CultureInfo.GetCultureInfo("es-AR"));
        return $"Volvemos a tomar pedidos el {fecha}.";
    }
}
