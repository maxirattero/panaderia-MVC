using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Rendering;
using Panaderia.Models.Entities;
using Panaderia.Models.DTOs;
using Panaderia.Models.Enums;
using Panaderia.MVC.Models;
using Panaderia.Services.Implementations;
using Panaderia.Services.Interfaces;

namespace Panaderia.MVC.Controllers
{
    public class ProductoController : Controller
    {
        private readonly IProductoService _productoService;
        private readonly ICategoriaService _categoriaService;
        private readonly IFormatoService _formatoService;
        private readonly ITamanoService _tamanoService;
        private readonly IRecetaService _recetaService;
        private readonly IEtiquetaService _etiquetaService;
        private readonly IInsumoService? _insumoService;

        public ProductoController(
            IProductoService productoService,
            ICategoriaService categoriaService,
            IFormatoService formatoService,
            ITamanoService tamanoService,
            IRecetaService recetaService,
            IEtiquetaService etiquetaService,
            IInsumoService? insumoService = null)
        {
            _productoService = productoService;
            _categoriaService = categoriaService;
            _formatoService = formatoService;
            _tamanoService = tamanoService;
            _recetaService = recetaService;
            _etiquetaService = etiquetaService;
            _insumoService = insumoService;
        }

        private async Task CargarDropdowns(Producto? producto = null, IEnumerable<int>? etiquetasSeleccionadas = null)
        {
            ViewBag.Categorias = new SelectList(await _categoriaService.GetAllAsync(), "Id", "Nombre", producto?.IdCategoria);
            ViewBag.Formatos = new SelectList(await _formatoService.GetAllAsync(), "Id", "Descripcion", producto?.IdFormato);
            ViewBag.Tamanos = new SelectList(await _tamanoService.GetAllAsync(), "Id", "Descripcion", producto?.IdTamano);
            ViewBag.Empaques = new SelectList(_insumoService == null ? [] : await _insumoService.GetEmpaquesAsync(), "Id", "Nombre", producto?.IdEmpaquePredeterminado);
            ViewBag.InsumosMateriales = _insumoService == null ? new List<Insumo>() : (await _insumoService.GetAllAsync())
                .Where(i => i.TipoInsumo != TipoInsumo.Ingrediente && (i.Activo || producto?.Materiales.Any(m => m.IdInsumo == i.Id) == true))
                .OrderBy(i => i.Nombre).ToList();

            ViewBag.Etiquetas = await _etiquetaService.GetAllAsync();
            ViewBag.EtiquetasSeleccionadas = etiquetasSeleccionadas?.ToList()
                ?? (producto is { Id: > 0 }
                        ? await _etiquetaService.GetIdsPorProductoAsync(producto.Id)
                        : new List<int>());
        }

        // GET: Productos
        public async Task<IActionResult> Index()
        {
            return View(await _productoService.GetAllAsync());
        }

        // GET: Detalles de Productos
        public async Task<IActionResult> Details(int? id)
        {
            if (id == null)
            {
                return NotFound();
            }

            var producto = await _productoService.GetByIdAsync(id.Value);
            if (producto == null)
            {
                return NotFound();
            }

            await CargarCostos(producto);
            return View(producto);
        }

        //GET: Crear Producto
        public async Task<IActionResult> Create()
        {
            await CargarDropdowns();
            ViewBag.CostoReceta = null;
            return View();
        }

        //POST : Crear Producto
        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<ActionResult> Create(Producto producto, int[]? idsEtiquetas, IFormFile? archivoImagen)
        {
            ModelState.AceptarCeroVacio(nameof(Producto.Stock));
            ModelState.Remove(nameof(Producto.Nombre));
            if (ModelState.IsValid)
            {
                producto.FechaCreacion = DateTime.UtcNow;
                try { await _productoService.CreateAsync(producto); }
                catch (InvalidOperationException ex) {
                    ModelState.AddModelError("", ex.Message);
                    await CargarDropdowns(producto, idsEtiquetas);
                    await CargarCostos(producto);
                    return View(producto);
                }
                await _etiquetaService.AsignarAProductoAsync(producto.Id, idsEtiquetas ?? Array.Empty<int>());

                var errorImagen = await GuardarImagenSubidaAsync(producto.Id, archivoImagen);
                if (errorImagen != null) TempData["ImagenError"] = errorImagen;

                return RedirectToAction(nameof(Index));
            }
            await CargarDropdowns(producto, idsEtiquetas);
            await CargarCostos(producto);
            return View(producto);
        }

        //GET: Editar Producto
        public async Task<IActionResult> Edit(int? id)
        {
            if (id == null)
            {
                return NotFound();
            }

            var producto = await _productoService.GetByIdAsync(id.Value);
            if (producto == null)
            {
                return NotFound();
            }
            await CargarDropdowns(producto);
            await CargarCostos(producto);
            return View(producto);
        }

        //POST: Editar Producto
        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> Edit(int id, Producto producto, int[]? idsEtiquetas, IFormFile? archivoImagen)
        {
            if (id != producto.Id) return NotFound();

            ModelState.AceptarCeroVacio(nameof(Producto.Stock));
            ModelState.Remove(nameof(Producto.Nombre));
            if (ModelState.IsValid)
            {
                var existe = await _productoService.GetByIdAsync(id);
                if (existe == null) return NotFound();

                try { await _productoService.UpdateAsync(producto); }
                catch (InvalidOperationException ex) {
                    ModelState.AddModelError("", ex.Message);
                    await CargarDropdowns(producto, idsEtiquetas);
                    await CargarCostos(producto);
                    return View(producto);
                }
                await _etiquetaService.AsignarAProductoAsync(id, idsEtiquetas ?? Array.Empty<int>());

                // Si subió un archivo, pisa la ImagenURL del form (GuardarImagenAsync la reescribe)
                var errorImagen = await GuardarImagenSubidaAsync(id, archivoImagen);
                if (errorImagen != null) TempData["ImagenError"] = errorImagen;

                return RedirectToAction(nameof(Index));
            }
            await CargarDropdowns(producto, idsEtiquetas);
            await CargarCostos(producto);
            return View(producto);
        }

        private async Task CargarCostos(Producto producto)
        {
            var receta = producto.Id > 0 ? await _recetaService.GetByProductoIdAsync(producto.Id) : null;
            ViewBag.CostoReceta = receta?.CostoIngredientesPorUnidad;
            var insumos = ViewBag.InsumosMateriales as List<Insumo>
                ?? (_insumoService == null ? [] : (await _insumoService.GetAllAsync()).ToList());
            try { ViewBag.Presentacion = PresentacionProducto.Calcular(producto, insumos.ToDictionary(i => i.Id), producto.IdEmpaquePredeterminado, producto.EtiquetaPredeterminada); }
            catch (InvalidOperationException ex) { ViewBag.Presentacion = new List<MaterialPedidoSnapshot>(); ViewBag.ErrorPresentacion = ex.Message; }
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> Duplicar(int id)
        {
            var copia = await _productoService.DuplicarAsync(id);
            if (copia == null) return NotFound();

            TempData["ProductoDuplicado"] = true;
            return RedirectToAction(nameof(Edit), new { id = copia.Id });
        }

        //POST: Eliminar Producto
        [HttpPost, ActionName("Delete")]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> DeleteConfirmed(int id)
        {
            await _productoService.DeleteAsync(id);
            return RedirectToAction(nameof(Index));
        }

        //POST: Mostrar/Ocultar producto en la tienda pública
        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> ToggleOculto(int id)
        {
            await _productoService.ToggleOcultoEnTiendaAsync(id);
            return RedirectToAction(nameof(Index));
        }

        //POST: Marcar/desmarcar producto como "por encargo" en la tienda
        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> TogglePorEncargo(int id)
        {
            await _productoService.TogglePorEncargoAsync(id);
            return RedirectToAction(nameof(Index));
        }

        // Valida y guarda una imagen subida. Devuelve el mensaje de error, o null si salió bien
        // (o si no vino archivo: es válido, significa que no se quiso cambiar la imagen).
        private async Task<string?> GuardarImagenSubidaAsync(int idProducto, IFormFile? imagen)
        {
            if (imagen == null || imagen.Length == 0) return null;

            var formatosPermitidos = new[] { "image/jpeg", "image/png", "image/webp" };
            if (!formatosPermitidos.Contains(imagen.ContentType))
                return "Formato no soportado. Usá JPG, PNG o WebP.";

            const int maxBytes = 2 * 1024 * 1024; // 2 MB
            if (imagen.Length > maxBytes)
                return "La imagen supera los 2 MB. Achicala o comprimila e intentá de nuevo.";

            using var ms = new MemoryStream();
            await imagen.CopyToAsync(ms);
            await _productoService.GuardarImagenAsync(idProducto, ms.ToArray(), imagen.ContentType);

            return null;
        }

        //POST: Subir imagen de producto desde el listado (se guarda en la DB, tabla ProductoImagenes)
        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> SubirImagen(int id, IFormFile? imagen)
        {
            if (imagen == null || imagen.Length == 0)
            {
                TempData["ImagenError"] = "No seleccionaste ninguna imagen.";
                return RedirectToAction(nameof(Index));
            }

            var error = await GuardarImagenSubidaAsync(id, imagen);
            if (error != null) TempData["ImagenError"] = error;

            return RedirectToAction(nameof(Index));
        }

    }
}
