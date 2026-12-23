using System.Globalization;
using Microsoft.AspNetCore.Mvc.ModelBinding;

namespace Panaderia.MVC.Models;

public static class CantidadFormulario
{
    public static string Valor(decimal? cantidad) => cantidad is null or 0
        ? string.Empty
        : cantidad.Value.ToString("0.############################", CultureInfo.InvariantCulture);

    // Solo para campos no anulables donde vacío significa cero. Un número inválido sigue dando error.
    public static bool AceptarCeroVacio(this ModelStateDictionary estado, string campo) =>
        estado[campo]?.AttemptedValue == "" && estado.Remove(campo);
}
