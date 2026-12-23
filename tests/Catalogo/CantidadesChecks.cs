using System.Net;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Panaderia.Models.Data;
using Panaderia.Models.Entities;
using Panaderia.Models.Enums;

static class CantidadesChecks
{
    public static async Task RunAsync(HttpClient cliente, PanaderiaContext db, Action<bool, string> check)
    {
        static string Campo(string html, string nombre)
        {
            var campo = Regex.Match(html, $"<input[^>]*name=\"{Regex.Escape(nombre)}\"[^>]*>");
            if (!campo.Success) throw new Exception("Falta el campo " + nombre);
            return WebUtility.HtmlDecode(Regex.Match(campo.Value, "value=\"([^\"]*)\"").Groups[1].Value);
        }

        var harina = new Insumo { Nombre = "Harina de prueba", UnidadBase = UnidadMedida.Gramos,
            StockActual = 42.75m, StockMinimo = 8.25m, CantidadRendimiento = 1000, FechaCreacion = DateTime.UtcNow };
        db.Insumos.Add(harina);
        await db.SaveChangesAsync();
        var ruta = "/Insumo/Edit/" + harina.Id;
        var editar = await cliente.GetStringAsync(ruta);
        check(Campo(editar, "StockActual") == "43" && Campo(editar, "StockMinimo") == "8"
            && (await cliente.GetStringAsync("/Insumo/Index")).Contains("43 g"), "Listado y edición muestran stock en gramos enteros");
        var datos = new Dictionary<string, string> {
            ["__RequestVerificationToken"] = Campo(editar, "__RequestVerificationToken"),
            ["Id"] = harina.Id.ToString(), ["Nombre"] = "Harina editada", ["UnidadBase"] = "0",
            ["StockActual"] = "43", ["StockMinimo"] = "8", ["PrecioCompra"] = "25", ["CantidadRendimiento"] = "1000"
        };
        async Task<Insumo> Guardar()
        {
            using var respuesta = await cliente.PostAsync(ruta, new FormUrlEncodedContent(datos));
            respuesta.EnsureSuccessStatusCode();
            return await db.Insumos.AsNoTracking().SingleAsync(i => i.Id == harina.Id);
        }
        check(await Guardar() is { Nombre: "Harina editada", StockActual: 42.75m, StockMinimo: 8.25m },
            "Editar el nombre conserva las fracciones del inventario y del mínimo");
        datos["StockActual"] = "7.5";
        check((await Guardar()).StockActual == 42.75m, "El servidor rechaza gramos fraccionarios");
        datos["StockActual"] = "0";
        datos["StockMinimo"] = "";
        check(await Guardar() is { StockActual: 0, StockMinimo: null }
            && Campo(await cliente.GetStringAsync(ruta), "StockActual") == "", "Se puede poner el stock en cero y quitar el mínimo");
        datos["StockActual"] = "";
        datos["Nombre"] = "Harina sin stock";
        check(await Guardar() is { Nombre: "Harina sin stock", StockActual: 0 }, "Stock en blanco se guarda sin error");
        datos["UnidadBase"] = "1";
        datos["StockActual"] = "7.5";
        check((await Guardar()).StockActual == 7.5m && Campo(await cliente.GetStringAsync(ruta), "StockActual") == "7.5",
            "Los mililitros conservan decimales");
        var alta = await cliente.GetStringAsync("/Insumo/Create");
        check(Campo(alta, "StockActual") == "" && Campo(alta, "StockMinimo") == "" && Campo(alta, "CantidadRendimiento") == "",
            "Las cantidades del alta de insumo empiezan vacías");
        check(Campo(await cliente.GetStringAsync("/Producto/Edit/101"), "Stock") == "", "Stock cero de producto se muestra vacío");
        var compra = await cliente.GetStringAsync("/Compra/Create");
        check(Campo(compra, "AporteMaxi") == "" && Campo(compra, "AporteAni") == "" && Campo(compra, "__CANTIDAD__") == "",
            "Las cantidades y aportes de la compra empiezan vacíos");
        var proveedor = new Proveedor { Nombre = "Proveedor de prueba" };
        var unidad = new UnidadCompra { Nombre = "Bolsa", IdInsumo = 105, FactorConversion = 1000 };
        db.AddRange(proveedor, unidad);
        await db.SaveChangesAsync();
        foreach (var (maxi, negocio) in new[] { ("", 200m), ("75", 125m) })
        {
            var clave = Guid.NewGuid();
            using var respuesta = await cliente.PostAsync("/Compra/Create", new FormUrlEncodedContent(new Dictionary<string, string> {
                ["__RequestVerificationToken"] = Campo(compra, "__RequestVerificationToken"),
                ["IdProveedor"] = proveedor.Id.ToString(), ["Fecha"] = DateTime.UtcNow.ToString("yyyy-MM-dd"),
                ["ClaveOperacion"] = clave.ToString(), ["CuentaPago"] = "1", ["AporteMaxi"] = maxi, ["AporteAni"] = "",
                ["Detalles[0].IdInsumo"] = "105", ["Detalles[0].IdUnidadCompra"] = unidad.Id.ToString(),
                ["Detalles[0].Cantidad"] = "2", ["Detalles[0].PrecioUnitario"] = "100"
            }));
            respuesta.EnsureSuccessStatusCode();
            var guardada = await db.ComprasProveedor.Include(c => c.Aportes).SingleAsync(c => c.ClaveOperacion == clave);
            check(guardada.Aportes.Sum(a => a.Monto) == 200m && guardada.Aportes.Single(a => a.Origen == OrigenFondos.MasaViva).Monto == negocio
                && guardada.Aportes.All(a => a.Origen != OrigenFondos.Ani), "Aporte en blanco no genera deuda y se asigna el resto al negocio");
        }
    }
}
