using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Rendering;
using Panaderia.Models.Entities;
using Panaderia.Models.Enums;
using Panaderia.MVC.Models;
using Panaderia.Services.Interfaces;

namespace Panaderia.MVC.Controllers;

public class InsumoController : Controller
{
    private readonly IInsumoService _insumoService;
    private readonly IProveedorService _proveedorService;

    public InsumoController(IInsumoService insumoService, IProveedorService proveedorService)
    {
        _insumoService = insumoService;
        _proveedorService = proveedorService;
    }

    public async Task<IActionResult> Index()
    {
        var insumos = await _insumoService.GetAllAsync();
        return View(insumos);
    }

    public async Task<IActionResult> Create()
    {
        await CargarDropdowns();
        return View();
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Create(Insumo insumo)
    {
        ValidarStock(insumo);
        if (!ModelState.IsValid)
        {
            await CargarDropdowns();
            return View(insumo);
        }
        insumo.FechaCreacion = DateTime.UtcNow;
        await _insumoService.CreateAsync(insumo);
        return RedirectToAction(nameof(Index));
    }

    public async Task<IActionResult> Edit(int? id)
    {
        if (id == null) return NotFound();
        var insumo = await _insumoService.GetByIdAsync(id.Value);
        if (insumo == null) return NotFound();
        await CargarDropdowns();
        return View(insumo);
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Edit(int id, Insumo insumo)
    {
        if (id != insumo.Id) return NotFound();
        var stockEnBlanco = ValidarStock(insumo);

        foreach (var key in ModelState.Keys
            .Where(k => k.StartsWith("UnidadesCompra[") || k.StartsWith("Proveedor")).ToList())
            ModelState.Remove(key);

        if (!ModelState.IsValid)
        {
            await CargarDropdowns();
            return View(insumo);
        }
        try
        {
            // El formulario muestra gramos enteros. Editar otro dato no debe redondear el inventario.
            if (insumo.UnidadBase == UnidadMedida.Gramos)
            {
                var original = await _insumoService.GetByIdAsync(id);
                if (original == null) return NotFound();
                if (original.UnidadBase == UnidadMedida.Gramos)
                {
                    if ((stockEnBlanco || insumo.StockActual != 0) && insumo.StockActual == original.StockVisible(original.StockActual))
                        insumo.StockActual = original.StockActual;
                    if (original.StockMinimo is decimal minimo && (insumo.StockMinimo ?? 0) == original.StockVisible(minimo)
                        && insumo.StockMinimo != 0)
                        insumo.StockMinimo = minimo;
                }
            }
            await _insumoService.UpdateAsync(insumo);
        }
        catch (InvalidOperationException ex)
        {
            ModelState.AddModelError(string.Empty, ex.Message);
            await CargarDropdowns();
            return View(insumo);
        }
        return RedirectToAction(nameof(Index));
    }

    [HttpPost, ActionName("Delete")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> DeleteConfirmed(int id)
    {
        await _insumoService.DeleteAsync(id);
        return RedirectToAction(nameof(Index));
    }

    private bool ValidarStock(Insumo insumo)
    {
        var enBlanco = ModelState.AceptarCeroVacio(nameof(Insumo.StockActual));
        if (insumo.UnidadBase == UnidadMedida.Gramos)
        {
            if (insumo.StockActual % 1 != 0)
                ModelState.AddModelError(nameof(Insumo.StockActual), "Ingresá gramos enteros.");
            if (insumo.StockMinimo is decimal minimo && minimo % 1 != 0)
                ModelState.AddModelError(nameof(Insumo.StockMinimo), "Ingresá gramos enteros.");
        }
        return enBlanco;
    }

    private async Task CargarDropdowns()
    {
        ViewBag.Proveedores = new SelectList(
            await _proveedorService.GetAllAsync(), "Id", "Nombre");
    }
}
