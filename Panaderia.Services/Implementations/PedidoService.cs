using Microsoft.EntityFrameworkCore;
using System.Security.Cryptography;
using System.Text.Json;
using Panaderia.Models.Data;
using Panaderia.Models.DTOs;
using Panaderia.Models.Entities;
using Panaderia.Models.Enums;
using Panaderia.Services.Interfaces;

namespace Panaderia.Services.Implementations
{
    public class PedidoService : IPedidoService
    {
        private readonly PanaderiaContext _context;
        private readonly TimeProvider _reloj;
        private readonly PausaTienda? _pausa;

        public PedidoService(PanaderiaContext context, TimeProvider? reloj = null, PausaTienda? pausa = null)
        {
            _context = context;
            _reloj = reloj ?? TimeProvider.System;
            _pausa = pausa;
        }

        // Serializa las escrituras de pedidos/producción para no perder ampliaciones.
        private async Task<Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction> IniciarMutacionAsync()
        {
            var transaction = await _context.Database.BeginTransactionAsync();
            try
            {
                await _context.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock(71001, 0)");
                return transaction;
            }
            catch
            {
                await transaction.DisposeAsync();
                throw;
            }
        }

        //listado de pedidos
        public async Task<IEnumerable<Pedido>> GetAllAsync()
        {
            return await _context.Pedidos
                .Include(p => p.Cliente)
                .Include(p => p.Detalles)
                    .ThenInclude(d => d.Producto)
                .ToListAsync();
        }

        //obtener un pedido por su ID
        public async Task<Pedido?> GetByIdAsync(int id)
        {
            return await _context.Pedidos
                .Include(p => p.Cliente)
                .Include(p => p.Detalles)
                    .ThenInclude(d => d.Producto)
                        .ThenInclude(p => p.Categoria)
                .Include(p => p.Detalles)
                    .ThenInclude(d => d.Producto)
                        .ThenInclude(p => p.Formato)
                .FirstOrDefaultAsync(p => p.Id == id);
        }

        //obtener pedidos por cliente
        public async Task<IEnumerable<Pedido>> GetByClienteAsync(int idCliente)
        {
            return await _context.Pedidos
                .Include(p => p.Cliente)
                .Include(p => p.Detalles)
                    .ThenInclude(d => d.Producto)
                .Where(p => p.IdCliente == idCliente)
                .ToListAsync();
        }

        //obtener pedidos por estado
        public Task<IEnumerable<Pedido>> GetByEstadoAsync(EstadoPedido estado) =>
            CargarListadoAsync(_context.Pedidos.Where(p => p.Estado == estado));

        public Task<IEnumerable<Pedido>> GetSinEntregarSemanaAsync()
        {
            var inicio = InicioSemanaActual();
            var fin = inicio.AddDays(7);
            return CargarListadoAsync(_context.Pedidos.Where(p =>
                (p.Estado == EstadoPedido.Pendiente || p.Estado == EstadoPedido.EnProduccion)
                && p.FechaEntrega >= inicio && p.FechaEntrega < fin));
        }

        private static async Task<IEnumerable<Pedido>> CargarListadoAsync(IQueryable<Pedido> pedidos)
        {
            return await pedidos
                .Include(p => p.Cliente)
                .Include(p => p.Detalles)
                    .ThenInclude(d => d.Producto)
                        .ThenInclude(p => p.Categoria)
                .Include(p => p.Detalles)
                    .ThenInclude(d => d.Producto)
                        .ThenInclude(p => p.Formato)
                // Bolsa elegida en el pedido, para el detalle y la impresión.
                .Include(p => p.Detalles)
                    .ThenInclude(d => d.Empaque)
                .OrderBy(p => p.FechaEntrega)
                .ThenBy(p => p.Id)
                .ToListAsync();
        }

        //obtener pedidos por fecha
        public async Task<IEnumerable<Pedido>> GetByFechaAsync(DateTime fecha)
        {
            return await _context.Pedidos
                .Include(p => p.Cliente)
                .Include(p => p.Detalles)
                    .ThenInclude(d => d.Producto)
                .Where(p => p.FechaCreacion.Date == fecha.Date)
                .ToListAsync();
        }

        //registrar un cobro parcial o total de un pedido y el Reporte de Caja
        public async Task RegistrarCobroAsync(int idPedido, decimal monto, CuentaCaja cuenta = CuentaCaja.Efectivo, DateTime? fecha = null, Guid? clave = null)
        {
            ReglasCaja.CuentaValida(cuenta, true);
            ReglasCaja.ImporteValido(monto);
            if (monto <= 0)
                throw new InvalidOperationException("El cobro debe ser mayor a cero.");

            await using var transaction = await IniciarMutacionAsync();
            if (clave.HasValue && await _context.ReportesCaja.AnyAsync(r => r.ClaveOperacion == clave)) return;
            await ReglasCaja.PeriodoAbiertoAsync(_context, fecha ?? DateTime.UtcNow);
            var pedido = await _context.Pedidos
                .Include(p => p.Cliente)
                .FirstOrDefaultAsync(p => p.Id == idPedido);
            if (pedido != null)
            {
                if (monto > pedido.SaldoPendiente)
                    throw new InvalidOperationException("El cobro no puede superar el saldo pendiente.");

                AplicarCobro(pedido, monto, cuenta, fecha, clave);
                await _context.SaveChangesAsync();
                await transaction.CommitAsync();
            }
        }

        private void AplicarCobro(Pedido pedido, decimal monto, CuentaCaja cuenta, DateTime? fecha = null, Guid? clave = null)
        {
            pedido.MontoCobrado += monto;
            pedido.FechaModificacion = DateTime.UtcNow;
            _context.ReportesCaja.Add(new ReporteCaja
            {
                Fecha = fecha ?? DateTime.UtcNow,
                Cuenta = cuenta,
                ClaveOperacion = clave,
                Tipo = TipoMovimiento.Ingreso,
                Categoria = CategoriaMovimiento.Venta,
                Monto = monto,
                Descripcion = $"Venta - {pedido.Cliente.NombreCompleto}",
                IdPedido = pedido.Id
            });
        }

        public async Task ActualizarSeleccionAsync(IEnumerable<int> ids, bool cobrar, bool entregar, CuentaCaja cuenta = CuentaCaja.Efectivo)
        {
            if (cobrar) ReglasCaja.CuentaValida(cuenta, true);
            var seleccion = ids.Distinct().ToArray();
            if (seleccion.Length == 0 || seleccion.Any(id => id <= 0))
                throw new InvalidOperationException("Seleccioná al menos un pedido válido.");
            if (!cobrar && !entregar)
                throw new InvalidOperationException("Elegí cobrar, entregar o ambas acciones.");

            await using var transaction = await IniciarMutacionAsync();
            await ReglasCaja.PeriodoAbiertoAsync(_context, DateTime.UtcNow);
            var pedidos = await _context.Pedidos.Include(p => p.Cliente)
                .Where(p => seleccion.Contains(p.Id)).OrderBy(p => p.Id).ToListAsync();
            if (pedidos.Count != seleccion.Length)
                throw new InvalidOperationException("Algún pedido ya no está disponible. Actualizá el listado y volvé a seleccionarlos.");
            if (entregar && !cobrar && pedidos.Any(p => !p.EstaPagado))
                throw new InvalidOperationException("Hay pedidos sin cobrar en la selección. Usá «Cobrar y entregar» o seleccioná solo pedidos cobrados. No se modificó ningún pedido.");

            foreach (var pedido in pedidos)
            {
                if (cobrar && pedido.SaldoPendiente > 0)
                    AplicarCobro(pedido, pedido.SaldoPendiente, cuenta);
                if (entregar && pedido.Estado != EstadoPedido.Entregado)
                {
                    pedido.Estado = EstadoPedido.Entregado;
                    pedido.FechaEntregaReal = DateTime.UtcNow;
                    await CongelarCostoAsync(pedido);
                    pedido.FechaModificacion = DateTime.UtcNow;
                }
            }
            await _context.SaveChangesAsync();
            await transaction.CommitAsync();
        }

        //crear un nuevo pedido
        public async Task CreateAsync(Pedido pedido)
        {
            await using var transaction = await IniciarMutacionAsync();
            await AplicarPrecioDeCostoAsync(pedido);
            await AplicarCostoEmpaqueAsync(pedido.Detalles);
            await ReservarStockAsync(pedido.Detalles);
            await _context.Pedidos.AddAsync(pedido);
            await _context.SaveChangesAsync();
            await transaction.CommitAsync();
        }

        private void ValidarDisponibilidadTienda(IEnumerable<Producto> productos, bool esRevendedor)
        {
            var ahora = _reloj.GetUtcNow();
            if (_pausa?.Aviso(ahora) is string aviso)
                throw new InvalidOperationException(aviso);
            DisponibilidadSemanal.ValidarPedido(productos, ahora, esRevendedor);
        }

        public async Task<Pedido> CrearOAmpliarDesdeTiendaAsync(Pedido pedido, bool esRevendedorAutenticado = false)
        {
            if (pedido.Detalles.Count == 0 || pedido.Detalles.Any(d => d.Cantidad <= 0))
                throw new InvalidOperationException("Agregá productos al pedido.");
            await using var transaction = await IniciarMutacionAsync();
            // Releer la bandera persistida dentro de la transacción; no confiar en el carrito.
            var ids = pedido.Detalles.Select(d => d.IdProducto).Distinct().ToArray();
            var productos = await _context.Productos.AsNoTracking().Where(p => ids.Contains(p.Id)).ToListAsync();
            // La excepción requiere una sesión mayorista y un cliente vinculado vigente.
            // Encontrar un revendedor por teléfono en el checkout público no alcanza.
            var encargoRevendedor = esRevendedorAutenticado && await _context.Clientes.AsNoTracking()
                .AnyAsync(c => c.Id == pedido.IdCliente && c.Revendedor);
            if (esRevendedorAutenticado && !encargoRevendedor)
                throw new InvalidOperationException("Tu cliente revendedor ya no está habilitado. Contactanos para revisar el acceso.");
            ValidarDisponibilidadTienda(productos, encargoRevendedor);
            foreach (var detalle in pedido.Detalles)
            {
                var producto = productos.Single(p => p.Id == detalle.IdProducto);
                detalle.IdEmpaque = producto.IdEmpaquePredeterminado;
                detalle.LlevaEtiqueta = producto.EtiquetaPredeterminada;
            }
            Pedido? existente = null;
            if (pedido.FechaEntrega is DateTime entrega && entrega.DayOfWeek == DayOfWeek.Saturday)
            {
                var inicio = DateTime.SpecifyKind(entrega.Date, DateTimeKind.Utc);
                var fin = inicio.AddDays(1);
                // Bloquear también la fila: un cobro o una entrega concurrentes no se pisan.
                var candidatos = await _context.Pedidos.FromSqlInterpolated($"SELECT * FROM \"Pedidos\" WHERE \"IdCliente\" = {pedido.IdCliente} AND NOT \"Anulado\" AND \"Estado\" IN (0, 2) AND \"FechaEntrega\" >= {inicio} AND \"FechaEntrega\" < {fin} ORDER BY \"Id\" LIMIT 1 FOR UPDATE")
                    .IgnoreQueryFilters().ToListAsync();
                existente = candidatos.FirstOrDefault();
                if (existente != null) await _context.Entry(existente).Collection(p => p.Detalles).LoadAsync();
            }
            await AplicarPrecioDeCostoAsync(pedido);
            // Un descuento global anterior no debe abaratar las nuevas líneas a costo.
            // Conservar ese pedido y registrar otro evita reescribir importes históricos.
            if (existente?.DescuentoPorcentaje > 0 &&
                (await _context.Clientes.FindAsync(pedido.IdCliente))?.PrecioDeCosto == true)
                existente = null;
            await AplicarCostoEmpaqueAsync(pedido.Detalles);
            // La excepción mayorista corresponde únicamente al ingreso desde la tienda.
            await ReservarStockAsync(pedido.Detalles, encargoRevendedor);
            // También cubrir una solicitud que atraviese el horario de cierre.
            ValidarDisponibilidadTienda(productos, encargoRevendedor);
            if (existente == null) _context.Pedidos.Add(pedido);
            else UnificacionPedido.Agregar(existente, pedido);
            await _context.SaveChangesAsync();
            await transaction.CommitAsync();
            return existente ?? pedido;
        }

        //actualizar un pedido existente
        public async Task UpdateAsync(Pedido pedido)
        {
            await using var transaction = await IniciarMutacionAsync();
            await ReglasCaja.PedidoEditableAsync(_context, pedido.Id);
            var existing = await _context.Pedidos
                .Include(p => p.Detalles)
                .FirstOrDefaultAsync(p => p.Id == pedido.Id);
            if (existing == null) return;

            // El modo de cada línea pertenece al pedido guardado, no a los datos
            // enviados por el navegador ni a la configuración actual del producto.
            var originales = existing.Detalles.ToDictionary(d => d.Id);
            var idsEditados = pedido.Detalles.Where(d => d.Id != 0).Select(d => d.Id).ToArray();
            if (idsEditados.Distinct().Count() != idsEditados.Length || idsEditados.Any(id => !originales.ContainsKey(id)))
                throw new InvalidOperationException("El detalle del pedido cambió. Recargá la página antes de guardar.");
            var detallesConStock = new List<DetallePedido>();
            foreach (var detalle in pedido.Detalles)
            {
                detalle.ReservaStock = false;
                var conservaEncargo = originales.TryGetValue(detalle.Id, out var original)
                    && original.IdProducto == detalle.IdProducto && !original.ReservaStock;
                if (!conservaEncargo) detallesConStock.Add(detalle);
            }

            existing.IdCliente = pedido.IdCliente;
            existing.FechaEntrega = pedido.FechaEntrega;
            existing.Notas = pedido.Notas;
            existing.FechaModificacion = DateTime.UtcNow;

            // Libera la reserva anterior dentro de la misma transacción: si la nueva
            // selección no alcanza, todo se revierte y el pedido queda intacto.
            await RestituirStockReservadoAsync(existing.Detalles);
            await AplicarPrecioDeCostoAsync(pedido);
            await AplicarCostoEmpaqueAsync(pedido.Detalles, originales);
            await ReservarStockAsync(detallesConStock);

            existing.DescuentoPorcentaje = pedido.DescuentoPorcentaje;
            existing.MontoTotal = pedido.MontoTotal;

            var producidas = existing.Detalles.GroupBy(d => d.IdProducto)
                .ToDictionary(g => g.Key, g => g.Sum(d => d.CantidadProducida));
            _context.DetallesPedido.RemoveRange(existing.Detalles);
            existing.Detalles.Clear();
            foreach (var d in pedido.Detalles)
            {
                var yaProducidas = Math.Min(d.Cantidad, producidas.GetValueOrDefault(d.IdProducto));
                producidas[d.IdProducto] = producidas.GetValueOrDefault(d.IdProducto) - yaProducidas;
                existing.Detalles.Add(new DetallePedido
                {
                    IdProducto = d.IdProducto,
                    Cantidad = d.Cantidad,
                    CantidadProducida = yaProducidas,
                    ReservaStock = d.ReservaStock,
                    PrecioUnitario = d.PrecioUnitario,
                    IdEmpaque = d.IdEmpaque,
                    LlevaEtiqueta = d.LlevaEtiqueta,
                    CostoEmpaque = d.CostoEmpaque,
                    MaterialesJson = d.MaterialesJson
                });
            }

            if (existing.Estado == EstadoPedido.EnProduccion && existing.Detalles.Any(d => d.Cantidad > d.CantidadProducida))
                existing.Estado = EstadoPedido.Pendiente;

            await _context.SaveChangesAsync();
            await transaction.CommitAsync();
        }

        //eliminar un pedido por su ID        
        public async Task DeleteAsync(int id)
        {
            await using var transaction = await IniciarMutacionAsync();
            await ReglasCaja.PedidoEditableAsync(_context, id);
            var pedido = await _context.Pedidos
                .Include(p => p.Detalles)
                .FirstOrDefaultAsync(p => p.Id == id);
            if (pedido == null) return;

            if (pedido.MontoCobrado > 0 || await _context.ReportesCaja.AnyAsync(r => r.IdPedido == id))
                throw new InvalidOperationException("El pedido tiene movimientos de caja. Conservá el historial y usá anular después de devolver lo cobrado.");

            await RestituirStockReservadoAsync(pedido.Detalles);
            _context.Pedidos.Remove(pedido);
            await _context.SaveChangesAsync();
            await transaction.CommitAsync();
        }

        // Verificar si un pedido existe por su ID
        public async Task<bool> ExistsAsync(int id)
        {
            return await _context.Pedidos.AnyAsync(p => p.Id == id);

        }

        // Anular pedido
        public async Task AnularAsync(int id)
        {
            await using var transaction = await IniciarMutacionAsync();
            await ReglasCaja.PedidoEditableAsync(_context, id);
            var pedido = await _context.Pedidos
                .Include(p => p.Detalles)
                .FirstOrDefaultAsync(p => p.Id == id);
            if (pedido == null) return;

            if (pedido.MontoCobrado > 0)
                throw new InvalidOperationException("Primero registrá la devolución de lo cobrado. Anular no borra los movimientos de dinero.");

            await RestituirStockReservadoAsync(pedido.Detalles);
            pedido.Anulado = true;


            await _context.SaveChangesAsync();
            await transaction.CommitAsync();
        }

        // Marcar pedido como entregado
        public async Task MarcarEntregadoAsync(int id)
        {
            await using var transaction = await IniciarMutacionAsync();
            await ReglasCaja.PeriodoAbiertoAsync(_context, DateTime.UtcNow);
            var pedido = await _context.Pedidos.FirstOrDefaultAsync(p => p.Id == id);
            if (pedido == null) return;
            if (pedido.Estado == EstadoPedido.Entregado) return;

            if (!pedido.EstaPagado)
                throw new InvalidOperationException("No se puede marcar como entregado: el pedido no está cobrado en su totalidad.");

            pedido.Estado = EstadoPedido.Entregado;
            pedido.FechaEntregaReal = DateTime.UtcNow;
            await CongelarCostoAsync(pedido);
            pedido.FechaModificacion = DateTime.UtcNow;
            await _context.SaveChangesAsync();
            await transaction.CommitAsync();
        }

        public async Task<decimal> GetTotalVendidoSemanaAsync()
        {
            var inicioSemana = DateTime.SpecifyKind(CalendarioCaja.Lunes(CalendarioCaja.Hoy).ToDateTime(TimeOnly.MinValue), DateTimeKind.Utc);
            var finSemana = inicioSemana.AddDays(7);

            return await _context.Pedidos
                .Where(p => p.FechaEntrega >= inicioSemana && p.FechaEntrega < finSemana)
                .SumAsync(p => (decimal?)p.MontoTotal) ?? 0m;
        }

        public async Task<decimal> GetTotalVendidoAsync(DateTime? fechaInicio, DateTime? fechaFin)
        {
            var pedidos = _context.Pedidos.AsQueryable();

            if (fechaInicio.HasValue)
                pedidos = pedidos.Where(p => p.FechaEntrega >= fechaInicio.Value);
            if (fechaFin.HasValue)
                pedidos = pedidos.Where(p => p.FechaEntrega < fechaFin.Value);

            return await pedidos.SumAsync(p => (decimal?)p.MontoTotal) ?? 0m;
        }

        public async Task<bool> ExisteCierreSemanalAsync(DateTime inicioSemana, DateTime finSemana)
        {
            return await _context.ReportesCaja
                .AnyAsync(r => r.FechaInicioPeriodo == inicioSemana && r.FechaFinPeriodo == finSemana);
        }

        public async Task<ResumenCierreSemanal> GetResumenCierreSemanalAsync(DateTime inicioSemana)
        {
            var finSemana = inicioSemana.AddDays(7);

            // Movimientos de caja de la semana, excluyendo cierres registrados
            var movimientos = await _context.ReportesCaja
                .Where(r => r.Fecha >= inicioSemana
                         && r.Fecha < finSemana
                         && !r.FechaInicioPeriodo.HasValue)
                .ToListAsync();

            decimal totalIngresos = movimientos.Where(r => r.Tipo == TipoMovimiento.Ingreso).Sum(r => r.Monto);
            decimal totalEgresos = movimientos.Where(r => r.Tipo == TipoMovimiento.Egreso).Sum(r => r.Monto);

            // Costo estimado desde recetas (informativo)
            var pedidos = await _context.Pedidos
                .Include(p => p.Detalles)
                    .ThenInclude(d => d.Producto)
                        .ThenInclude(p => p.Categoria)
                .Include(p => p.Detalles)
                    .ThenInclude(d => d.Producto)
                        .ThenInclude(p => p.Formato)
                .Where(p => p.Estado == EstadoPedido.Entregado
                         && p.FechaEntrega >= inicioSemana
                         && p.FechaEntrega < finSemana)
                .ToListAsync();

            var gruposPorProducto = pedidos
                .SelectMany(p => p.Detalles)
                .GroupBy(d => d.IdProducto)
                .ToList();

            var detalles = new List<CostoProductoItem>();
            decimal costoTotal = 0m;

            foreach (var grupo in gruposPorProducto)
            {
                var primerDetalle = grupo.First();
                int cantidadTotal = grupo.Sum(d => d.Cantidad);

                var receta = await _context.Recetas
                    .Include(r => r.Detalles)
                        .ThenInclude(rd => rd.Insumo)
                    .Include(r => r.Detalles).ThenInclude(rd => rd.SubReceta)
                        .ThenInclude(sr => sr!.Detalles).ThenInclude(sd => sd.Insumo)
                    .FirstOrDefaultAsync(r => r.IdProducto == grupo.Key);

                if (receta != null) await GrafoSubRecetas.CompletarAsync(_context, [receta]);
                decimal costoUnitario = receta?.CostoIngredientesPorUnidad
                    ?? primerDetalle.Producto.CostoManual ?? 0m;

                detalles.Add(new CostoProductoItem
                {
                    NombreProducto = primerDetalle.Producto.NombreVisible,
                    CantidadVendida = cantidadTotal,
                    CostoUnitario = costoUnitario,
                    CostoEmpaque = grupo.Sum(d => d.Cantidad * d.CostoEmpaque)
                });

                costoTotal += costoUnitario * cantidadTotal + grupo.Sum(d => d.Cantidad * d.CostoEmpaque);
            }

            return new ResumenCierreSemanal
            {
                TotalIngresos = totalIngresos,
                TotalEgresos = totalEgresos,
                CostoInsumos = costoTotal,
                DetallesCosto = detalles
            };
        }

        private DateTime InicioSemanaActual()
        {
            var hoy = DateOnly.FromDateTime(CalendarioCaja.Local(_reloj.GetUtcNow().UtcDateTime));
            // FechaEntrega guarda la fecha calendario como UTC, sin desplazarla por huso horario.
            return DateTime.SpecifyKind(CalendarioCaja.Lunes(hoy).ToDateTime(TimeOnly.MinValue), DateTimeKind.Utc);
        }

        private IQueryable<Pedido> PedidosPendientesDeLaSemana()
        {
            var inicio = InicioSemanaActual();
            var fin = inicio.AddDays(7);
            return _context.Pedidos.Where(p => p.Estado == EstadoPedido.Pendiente
                && p.FechaEntrega >= inicio && p.FechaEntrega < fin);
        }

        public async Task<TotalesPedidosSemana> GetTotalesSemanaAsync()
        {
            var inicio = InicioSemanaActual();
            var fin = inicio.AddDays(7);
            // El filtro global excluye anulados. No se descuentan unidades producidas ni reservadas.
            var pedidos = await _context.Pedidos.AsNoTracking()
                .Where(p => (p.Estado == EstadoPedido.Pendiente || p.Estado == EstadoPedido.EnProduccion)
                    && p.FechaEntrega >= inicio && p.FechaEntrega < fin)
                .Include(p => p.Detalles).ThenInclude(d => d.Producto).ThenInclude(p => p.Categoria)
                .Include(p => p.Detalles).ThenInclude(d => d.Producto).ThenInclude(p => p.Formato)
                .Include(p => p.Detalles).ThenInclude(d => d.Producto).ThenInclude(p => p.Tamano)
                .Include(p => p.Detalles).ThenInclude(d => d.Empaque)
                .ToListAsync();
            var detalles = pedidos.SelectMany(p => p.Detalles).ToList();
            var orden = StringComparer.Create(new System.Globalization.CultureInfo("es-AR"), ignoreCase: true);
            var productos = detalles
                .GroupBy(d => d.IdProducto)
                .Select(g =>
                {
                    var producto = g.First().Producto;
                    return new ProductoPedidoSemana(g.Key, producto.Categoria.Nombre.Trim(), producto.NombreVisible,
                        producto.Formato?.Descripcion.Trim(), producto.Tamano?.Descripcion.Trim(), g.Sum(d => d.Cantidad));
                })
                .OrderBy(p => p.Categoria, orden)
                .ThenBy(p => p.NombreProducto, orden)
                .ThenBy(p => p.Formato, orden)
                .ThenBy(p => p.Tamano, orden)
                .ThenBy(p => p.IdProducto)
                .ToList();
            return new TotalesPedidosSemana(DateOnly.FromDateTime(inicio), pedidos.Count,
                detalles.Where(d => string.Equals(d.Producto.Formato?.Descripcion.Trim(), "Molde", StringComparison.OrdinalIgnoreCase)).Sum(d => d.Cantidad),
                detalles.Where(d => string.Equals(d.Producto.Formato?.Descripcion.Trim(), "Campo", StringComparison.OrdinalIgnoreCase)).Sum(d => d.Cantidad),
                detalles.Where(d => d.Empaque?.EsBolsaPapel == false).Sum(d => d.Cantidad),
                detalles.Where(d => d.Empaque?.EsBolsaPapel == true).Sum(d => d.Cantidad)) { Productos = productos };
        }

        private IQueryable<DetallePedido> DetallesPendientesDeLaSemana()
        {
            var pedidos = PedidosPendientesDeLaSemana().Select(p => p.Id);
            return _context.DetallesPedido.Where(d => pedidos.Contains(d.IdPedido)
                && d.Cantidad > d.CantidadProducida);
        }

        private static string RevisionPedidos(IEnumerable<DetallePedido> detalles) =>
            Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(detalles.OrderBy(d => d.Id)
                .Select(d => new { d.Id, d.Cantidad, d.CantidadProducida, FechaEntrega = d.Pedido.FechaEntrega?.Ticks / 10 }))));

        private static string RevisionStock(ProduccionStock stock) =>
            Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new { stock.Id, stock.IdProducto, stock.Cantidad, Fecha = stock.Fecha.Ticks / 10 })));

        public async Task PrepararConfirmacionAsync(List<ItemProduccionSeleccionable> items)
        {
            var ids = items.Select(i => i.IdProducto).Distinct().ToList();
            var detalles = await DetallesPendientesDeLaSemana().AsNoTracking()
                .Include(d => d.Pedido).Where(d => ids.Contains(d.IdProducto)).ToListAsync();
            var stockIds = items.Where(i => i.EsStock).Select(i => i.IdProduccionStock).ToList();
            var stocks = await _context.ProduccionStock.AsNoTracking().Where(s => stockIds.Contains(s.Id)).ToDictionaryAsync(s => s.Id);
            foreach (var item in items)
            {
                var pendientes = detalles.Where(d => d.IdProducto == item.IdProducto).ToList();
                item.Revision = item.EsStock
                    ? stocks.TryGetValue(item.IdProduccionStock, out var stock) ? RevisionStock(stock) : string.Empty
                    : RevisionPedidos(pendientes);
                var cantidadActual = item.EsStock
                    ? stocks.GetValueOrDefault(item.IdProduccionStock)?.Cantidad ?? 0
                    : pendientes.Sum(d => d.Cantidad - d.CantidadProducida);
                if (item.CantidadSugerida > 0 && item.CantidadSugerida != cantidadActual) item.Revision = string.Empty;
            }
        }

        // Confirmar producción y descontar stock de insumos.
        // Los items marcados como stock (EsStock) suman Producto.Stock y limpian su fila del buffer.
        public async Task<List<string>> ConfirmarProduccionAsync(List<ItemProduccionSeleccionable> items)
        {
            await using var transaction = await IniciarMutacionAsync();
            var pedidosDeLaSemana = PedidosPendientesDeLaSemana();
            var seleccionados = items.Where(i => i.Seleccionado).ToList();
            if (seleccionados.Count == 0) return ["No seleccionaste ningún producto para producir."];
            if (seleccionados.GroupBy(i => (i.IdProducto, i.EsStock)).Any(g => g.Count() > 1))
                return ["Hay productos repetidos en la confirmación. Volvé a abrir Producción."];

            // Se consulta y valida dentro del mismo bloqueo que protege el descuento.
            var pedidos = await pedidosDeLaSemana.Include(p => p.Detalles).ToListAsync();
            var detalles = pedidos.SelectMany(p => p.Detalles).Where(d => d.Cantidad > d.CantidadProducida).ToList();
            var stockIds = seleccionados.Where(i => i.EsStock).Select(i => i.IdProduccionStock).ToList();
            var stocks = await _context.ProduccionStock.Where(s => stockIds.Contains(s.Id)).ToDictionaryAsync(s => s.Id);
            var warnings = new List<string>();
            var bufferIdsAEliminar = new List<int>();
            var producciones = new List<(ItemProduccionSeleccionable Item, Receta Receta)>();
            var necesidades = new Dictionary<int, decimal>();

            foreach (var item in seleccionados)
            {
                var pendientes = detalles.Where(d => d.IdProducto == item.IdProducto).ToList();
                var cantidadPendiente = pendientes.Sum(d => d.Cantidad - d.CantidadProducida);
                var revisionActual = RevisionPedidos(pendientes);
                if (item.EsStock)
                {
                    if (!stocks.TryGetValue(item.IdProduccionStock, out var stock) || stock.IdProducto != item.IdProducto)
                        return ["Esta producción ya fue confirmada o cambió. Volvé a abrir Producción."];
                    cantidadPendiente = stock.Cantidad;
                    revisionActual = RevisionStock(stock);
                }
                if (cantidadPendiente == 0 || string.IsNullOrEmpty(item.Revision) || item.Revision != revisionActual)
                    return ["Esta producción ya fue confirmada o cambió. Volvé a abrir Producción antes de confirmar."];
                if (item.CantidadAProducir <= 0 || item.CantidadAProducir != decimal.Truncate(item.CantidadAProducir)
                    || item.CantidadAProducir > cantidadPendiente)
                    return ["La cantidad a producir debe ser un entero positivo y no superar lo pendiente. Para unidades adicionales, agregá producción para stock."];

                var receta = await _context.Recetas
                    .Include(r => r.Detalles).ThenInclude(d => d.Insumo)
                    .FirstOrDefaultAsync(r => r.Id == item.IdReceta && r.IdProducto == item.IdProducto);

                if (receta == null)
                {
                    warnings.Add($"No se encontró la receta de {item.NombreProducto}.");
                    continue;
                }
                if (receta.TamanioLote <= 0)
                {
                    warnings.Add($"La receta de {item.NombreProducto} no tiene un tamaño de lote válido.");
                    continue;
                }

                decimal vecesReceta = item.CantidadAProducir / receta.TamanioLote;
                await GrafoSubRecetas.CompletarAsync(_context, [receta]);

                foreach (var d in receta.Detalles)
                {
                    decimal cantidadNecesaria;
                    if (d.PorcentajePanadero.HasValue)
                    {
                        if (receta.SumaPorcentajes == 0) continue;
                        cantidadNecesaria = (receta.TamanioLote * receta.PesoUnitario / receta.SumaPorcentajes)
                                            * d.PorcentajePanadero.Value * vecesReceta;
                    }
                    else
                    {
                        cantidadNecesaria = d.CantidadFija!.Value * receta.TamanioLote * vecesReceta;
                    }

                    if (d.SubReceta != null)
                    {
                        foreach (var ingrediente in d.SubReceta.Desglosar(cantidadNecesaria, item.CantidadAProducir))
                            necesidades[ingrediente.Insumo.Id] = necesidades.GetValueOrDefault(ingrediente.Insumo.Id) + ingrediente.Cantidad;
                    }
                    else if (d.IdInsumo is int insumoId)
                        necesidades[insumoId] = necesidades.GetValueOrDefault(insumoId) + cantidadNecesaria;
                }

                producciones.Add((item, receta));
            }

            var insumos = await _context.Insumos
                .Where(i => necesidades.Keys.Contains(i.Id))
                .ToDictionaryAsync(i => i.Id);

            foreach (var (idInsumo, cantidadNecesaria) in necesidades)
            {
                if (!insumos.TryGetValue(idInsumo, out var insumo))
                {
                    warnings.Add("Un insumo de la receta ya no existe.");
                    continue;
                }

                if (insumo.StockActual < cantidadNecesaria)
                {
                    // En gramos, indicar cuánto hace falta pesar, incluso si falta menos de un gramo.
                    var necesaria = insumo.UnidadBase == UnidadMedida.Gramos ? decimal.Ceiling(cantidadNecesaria) : cantidadNecesaria;
                    var disponible = insumo.StockVisible(insumo.StockActual);
                    var faltante = insumo.UnidadBase == UnidadMedida.Gramos && necesaria == disponible
                        ? " (falta menos de 1 g)" : "";
                    warnings.Add($"Stock insuficiente: {insumo.Nombre} – necesitás {necesaria:0.###} {insumo.UnidadBase}, tenés {disponible:0.###}{faltante}");
                }
            }

            // Si falta algo, no persiste ningún descuento ni la producción parcial.
            if (warnings.Any()) return warnings;

            foreach (var (idInsumo, cantidadNecesaria) in necesidades)
                insumos[idInsumo].StockActual -= cantidadNecesaria;

            foreach (var (item, _) in producciones)
            {
                // Producción para stock: suma unidades al inventario del producto y marca el buffer para limpieza
                if (item.EsStock)
                {
                    var producto = await _context.Productos.FindAsync(item.IdProducto);
                    if (producto != null)
                    {
                        producto.Stock += (int)item.CantidadAProducir;
                        producto.SinStock = !producto.PorEncargo && producto.Stock <= 0;
                    }

                    var fila = stocks[item.IdProduccionStock];
                    fila.Cantidad -= (int)item.CantidadAProducir;
                    if (fila.Cantidad == 0)
                        bufferIdsAEliminar.Add(item.IdProduccionStock);
                }
                else
                {
                    var restantes = (int)item.CantidadAProducir;
                    foreach (var detalle in detalles.Where(d => d.IdProducto == item.IdProducto)
                        .OrderBy(d => d.Pedido.FechaEntrega).ThenBy(d => d.IdPedido).ThenBy(d => d.Id))
                    {
                        var cantidad = Math.Min(restantes, detalle.Cantidad - detalle.CantidadProducida);
                        detalle.CantidadProducida += cantidad;
                        restantes -= cantidad;
                        if (restantes == 0) break;
                    }
                }
            }

            // Un pedido mixto sigue pendiente hasta producir todos sus productos.
            var productosConfirmados = producciones.Where(p => !p.Item.EsStock).Select(p => p.Item.IdProducto).ToHashSet();
            foreach (var pedido in pedidos.Where(p => p.Detalles.Any(d => productosConfirmados.Contains(d.IdProducto))
                && p.Detalles.All(d => d.CantidadProducida >= d.Cantidad)))
                pedido.Estado = EstadoPedido.EnProduccion;

            if (bufferIdsAEliminar.Any())
            {
                var filas = await _context.ProduccionStock
                    .Where(s => bufferIdsAEliminar.Contains(s.Id))
                    .ToListAsync();
                _context.ProduccionStock.RemoveRange(filas);
            }

            await _context.SaveChangesAsync();
            await transaction.CommitAsync();
            return warnings;
        }

        // ─── Buffer de producción para stock ────────────────────────────────

        public async Task AgregarProduccionStockAsync(int idProducto, int cantidad)
        {
            if (cantidad < 1) return;
            await using var transaction = await IniciarMutacionAsync();

            var existente = await _context.ProduccionStock
                .FirstOrDefaultAsync(s => s.IdProducto == idProducto);

            if (existente != null)
            {
                existente.Cantidad += cantidad;
                existente.Fecha = DateTime.UtcNow;
            }
            else
            {
                _context.ProduccionStock.Add(new ProduccionStock
                {
                    IdProducto = idProducto,
                    Cantidad = cantidad,
                    Fecha = DateTime.UtcNow
                });
            }

            await _context.SaveChangesAsync();
            await transaction.CommitAsync();
        }

        public async Task<List<ProduccionStock>> GetProduccionStockAsync()
        {
            return await _context.ProduccionStock
                .Include(s => s.Producto).ThenInclude(p => p.Categoria)
                .Include(s => s.Producto).ThenInclude(p => p.Formato)
                .OrderBy(s => s.Fecha)
                .ToListAsync();
        }

        public async Task QuitarProduccionStockAsync(int id)
        {
            await using var transaction = await IniciarMutacionAsync();
            var fila = await _context.ProduccionStock.FindAsync(id);
            if (fila == null) return;

            _context.ProduccionStock.Remove(fila);
            await _context.SaveChangesAsync();
            await transaction.CommitAsync();
        }

        // Producción combinada: pedidos pendientes + buffer de stock, sumado por producto.
        // Los productos destildados en el dashboard de Producción quedan fuera.
        private IQueryable<DetallePedido> DetallesConfirmadosDeLaSemana()
        {
            var inicio = InicioSemanaActual();
            var fin = inicio.AddDays(7);
            return _context.DetallesPedido.Where(d => d.CantidadProducida > 0
                && d.Pedido.FechaEntrega >= inicio && d.Pedido.FechaEntrega < fin);
        }

        private async Task<List<(int IdProducto, Producto Producto, int Cantidad)>> GetProduccionCombinadaAsync(IEnumerable<int>? productosExcluidos = null, bool confirmada = false)
        {
            var excluidos = productosExcluidos?.ToHashSet() ?? new HashSet<int>();
            var detalles = await (confirmada ? DetallesConfirmadosDeLaSemana() : DetallesPendientesDeLaSemana())
                .Include(d => d.Producto).ThenInclude(p => p.Categoria)
                .Include(d => d.Producto).ThenInclude(p => p.Formato)
                .ToListAsync();

            var acumulado = new Dictionary<int, (Producto Producto, int Cantidad)>();

            foreach (var d in detalles)
            {
                if (acumulado.TryGetValue(d.IdProducto, out var actual))
                    acumulado[d.IdProducto] = (actual.Producto, actual.Cantidad + (confirmada ? d.CantidadProducida : d.Cantidad - d.CantidadProducida));
                else
                    acumulado[d.IdProducto] = (d.Producto, confirmada ? d.CantidadProducida : d.Cantidad - d.CantidadProducida);
            }

            var stock = await _context.ProduccionStock
                .Where(s => !confirmada)
                .Include(s => s.Producto).ThenInclude(p => p.Categoria)
                .Include(s => s.Producto).ThenInclude(p => p.Formato)
                .ToListAsync();

            foreach (var s in stock)
            {
                if (acumulado.TryGetValue(s.IdProducto, out var actual))
                    acumulado[s.IdProducto] = (actual.Producto, actual.Cantidad + s.Cantidad);
                else
                    acumulado[s.IdProducto] = (s.Producto, s.Cantidad);
            }

            return acumulado
                .Where(kv => !excluidos.Contains(kv.Key))
                .Select(kv => (IdProducto: kv.Key, kv.Value.Producto, kv.Value.Cantidad))
                .OrderBy(x => x.Producto.Categoria?.Nombre)
                .ThenBy(x => x.Producto.Masa)
                .ToList();
        }

        // Resumen combinado por producto (pedidos + stock) para impresión de plan
        public async Task<List<ResumenProductoItem>> GetProduccionCombinadaResumenAsync(IEnumerable<int>? productosExcluidos = null)
        {
            var combinada = await GetProduccionCombinadaAsync(productosExcluidos);
            return combinada
                .Select(x => new ResumenProductoItem(x.IdProducto, x.Producto.NombreVisible, x.Cantidad) { Formato = x.Producto.Formato?.Descripcion })
                .ToList();
        }

        // Resumen de producción (entregas pendientes de la semana, anulados excluidos por query filter).
        // PorProducto y PorBolsa son solo de pedidos; sub-recetas y agua reflejan produccion completa (pedidos + stock).
        public async Task<(List<ResumenProductoItem> PorProducto, List<ResumenBolsaItem> PorBolsa, List<ResumenSubRecetaItem> PorSubReceta, decimal TotalAgua)> GetResumenProduccionAsync(IEnumerable<int>? productosExcluidos = null, bool confirmada = false)
        {
            var excluidos = productosExcluidos?.ToHashSet() ?? new HashSet<int>();

            var detalles = (await (confirmada ? DetallesConfirmadosDeLaSemana() : DetallesPendientesDeLaSemana())
                .Include(d => d.Producto)
                    .ThenInclude(p => p.Categoria)
                .Include(d => d.Producto)
                    .ThenInclude(p => p.Formato)
                .Include(d => d.Empaque)
                .ToListAsync())
                .Where(d => !excluidos.Contains(d.IdProducto))
                .ToList();

            var porProducto = detalles
                .GroupBy(d => d.IdProducto)
                .Select(g => new
                {
                    IdProducto = g.Key,
                    Producto = g.First().Producto,
                    Cantidad = g.Sum(d => confirmada ? d.CantidadProducida : d.Cantidad - d.CantidadProducida)
                })
                .OrderBy(x => x.Producto.Categoria?.Nombre)
                .ThenBy(x => x.Producto.Masa)
                .Select(x => new ResumenProductoItem(x.IdProducto, x.Producto.NombreVisible, x.Cantidad) { Formato = x.Producto.Formato?.Descripcion })
                .ToList();

            // El tipo de bolsa sale del empaque elegido: los marcados como "bolsa de papel"
            // suman en Papel y el resto en Sellado. Los renglones sin empaque no cuentan.
            var porBolsa = detalles
                .Where(d => d.Empaque != null)
                .GroupBy(d => d.Empaque!.EsBolsaPapel ? TipoBolsa.Papel : TipoBolsa.Sellado)
                .OrderBy(g => g.Key)
                .Select(g => new ResumenBolsaItem(g.Key, g.Sum(d => confirmada ? d.CantidadProducida : d.Cantidad - d.CantidadProducida)))
                .ToList();

            // Produccion completa (pedidos + stock) para sub-recetas y agua
            var combinada = await GetProduccionCombinadaAsync(productosExcluidos, confirmada);

            var porSubReceta = new List<ResumenSubRecetaItem>();
            decimal totalAgua = 0m;

            foreach (var prod in combinada)
            {
                var receta = await _context.Recetas
                    .Include(r => r.Detalles)
                        .ThenInclude(d => d.Insumo)
                    .Include(r => r.Detalles)
                        .ThenInclude(d => d.SubReceta)
                            .ThenInclude(s => s.Detalles)
                                .ThenInclude(sd => sd.Insumo)
                    .FirstOrDefaultAsync(r => r.IdProducto == prod.IdProducto);

                if (receta == null) continue;

                decimal vecesReceta = (decimal)prod.Cantidad / receta.TamanioLote;

                foreach (var det in receta.Detalles.Where(d => d.IdSubReceta.HasValue && d.SubReceta != null))
                {
                    if (!det.PorcentajePanadero.HasValue || receta.SumaPorcentajes == 0) continue;

                    decimal gramosBase = (receta.TamanioLote * receta.PesoUnitario
                                          / receta.SumaPorcentajes)
                                         * det.PorcentajePanadero.Value * vecesReceta;

                    decimal gramosConMargen = gramosBase * (1 + det.SubReceta!.MargenSeguridad);

                    var existing = porSubReceta.FirstOrDefault(s => s.IdSubReceta == det.SubReceta.Id);
                    if (existing == null)
                    {
                        existing = new ResumenSubRecetaItem
                        {
                            IdSubReceta = det.SubReceta.Id,
                            Nombre = det.SubReceta.Nombre
                        };
                        porSubReceta.Add(existing);
                    }
                    existing.TotalGramos += gramosConMargen;
                }

                // Accumulate water from direct recipe ingredients
                foreach (var det in receta.Detalles.Where(d => d.IdInsumo.HasValue && d.Insumo != null
                    && d.Insumo.TipoInsumo == TipoInsumo.Ingrediente))
                {
                    if (det.Insumo!.Nombre.Contains("agua", StringComparison.OrdinalIgnoreCase)
                        && det.PorcentajePanadero.HasValue && receta.SumaPorcentajes > 0)
                    {
                        decimal gramosAgua = (receta.TamanioLote * receta.PesoUnitario
                                             / receta.SumaPorcentajes)
                                            * det.PorcentajePanadero.Value * vecesReceta;
                        totalAgua += gramosAgua;
                    }
                }
            }

            // Desglosar todos los niveles: las rutas muestran de qué base proviene cada insumo.
            var grafoSubRecetas = await GrafoSubRecetas.CargarAsync(_context);
            foreach (var srItem in porSubReceta)
            {
                if (!grafoSubRecetas.TryGetValue(srItem.IdSubReceta, out var subReceta)) continue;
                foreach (var ingrediente in subReceta.Desglosar(srItem.TotalGramos, srItem.TotalGramos / 100m))
                    srItem.Ingredientes.Add(new ResumenSubRecetaIngrediente
                    {
                        NombreInsumo = ingrediente.Nombre,
                        Cantidad = ingrediente.Cantidad,
                        Unidad = ingrediente.Insumo.UnidadBase switch
                        {
                            UnidadMedida.Mililitros => "ml",
                            UnidadMedida.Unidades => "u",
                            _ => "g"
                        }
                    });
            }
            return (porProducto, porBolsa, porSubReceta, totalAgua);
        }

        // Reserva unidades al registrar el pedido. ExecuteUpdate hace que la condición
        // Stock >= cantidad se aplique en la base, evitando sobreventas simultáneas.
        private async Task ReservarStockAsync(IEnumerable<DetallePedido> detalles, bool encargoRevendedor = false)
        {
            var detallesLista = detalles.Where(d => d.Cantidad > 0).ToList();
            foreach (var detalle in detallesLista)
                detalle.ReservaStock = false;

            var cantidadesPorProducto = detallesLista
                .GroupBy(d => d.IdProducto)
                .ToDictionary(g => g.Key, g => g.Sum(d => d.Cantidad));
            if (!cantidadesPorProducto.Any()) return;

            var productos = await _context.Productos.AsNoTracking().Include(p => p.Categoria)
                .Where(p => cantidadesPorProducto.Keys.Contains(p.Id))
                .ToDictionaryAsync(p => p.Id);

            foreach (var (idProducto, cantidad) in cantidadesPorProducto)
            {
                if (!productos.TryGetValue(idProducto, out var producto))
                    throw new InvalidOperationException("Uno de los productos del pedido ya no existe.");

                // El panel usa la configuración del producto, independientemente del cliente.
                // La tienda habilita explícitamente el encargo para un revendedor verificado.
                if (producto.EsPorEncargoPara(encargoRevendedor)) continue;

                var filasActualizadas = await _context.Productos
                    .Where(p => p.Id == idProducto && !p.PorEncargo && p.Stock >= cantidad)
                    .ExecuteUpdateAsync(setters => setters
                        .SetProperty(p => p.Stock, p => p.Stock - cantidad)
                        .SetProperty(p => p.SinStock, p => p.Stock - cantidad <= 0));

                if (filasActualizadas == 0)
                {
                    var nombre = string.IsNullOrWhiteSpace(producto.Nombre) ? "el producto seleccionado" : producto.Nombre;
                    throw new InvalidOperationException($"No hay stock suficiente de {nombre}. Ajustá la cantidad del pedido.");
                }

                foreach (var detalle in detallesLista.Where(d => d.IdProducto == idProducto))
                    detalle.ReservaStock = true;
            }
        }

        // Devuelve únicamente las unidades que esta app había reservado al crear o editar el pedido.
        private async Task RestituirStockReservadoAsync(IEnumerable<DetallePedido> detalles)
        {
            var cantidadesPorProducto = detalles
                .Where(d => d.ReservaStock && d.Cantidad > 0)
                .GroupBy(d => d.IdProducto)
                .ToDictionary(g => g.Key, g => g.Sum(d => d.Cantidad));

            foreach (var (idProducto, cantidad) in cantidadesPorProducto)
            {
                await _context.Productos
                    .Where(p => p.Id == idProducto)
                    .ExecuteUpdateAsync(setters => setters
                        .SetProperty(p => p.Stock, p => p.Stock + cantidad)
                        .SetProperty(p => p.SinStock, p => !p.PorEncargo && p.Stock + cantidad <= 0));
            }
        }

        private async Task CongelarCostoAsync(Pedido pedido)
        {
            await _context.Entry(pedido).Collection(p => p.Detalles).LoadAsync();
            var costos = await GetPreciosCostoAsync(pedido.Detalles.Select(d => d.IdProducto));
            foreach (var d in pedido.Detalles)
            {
                if (d.FechaCosto.HasValue) continue;
                d.CostoIngredientes = costos.TryGetValue(d.IdProducto, out var costo) ? costo : null;
                d.FechaCosto = DateTime.UtcNow;
            }
        }

        public async Task RegistrarDevolucionAsync(int idPedido, decimal monto, CuentaCaja cuenta, DateTime fecha, Guid clave, string? motivo)
        {
            ReglasCaja.CuentaValida(cuenta, true); ReglasCaja.ImporteValido(monto);
            if (clave == Guid.Empty || string.IsNullOrWhiteSpace(motivo)) throw new InvalidOperationException("Indicá el motivo de la devolución.");
            await using var tx = await IniciarMutacionAsync();
            if (await _context.ReportesCaja.AnyAsync(r => r.ClaveOperacion == clave)) return;
            await ReglasCaja.PeriodoAbiertoAsync(_context, fecha);
            var p = await _context.Pedidos.SingleOrDefaultAsync(p => p.Id == idPedido) ?? throw new InvalidOperationException("No se encontró el pedido.");
            if (monto > p.MontoCobrado) throw new InvalidOperationException("La devolución supera lo cobrado del pedido.");
            p.MontoCobrado -= monto;
            p.FechaModificacion = DateTime.UtcNow;
            _context.ReportesCaja.Add(new() { Fecha = fecha, Cuenta = cuenta, Tipo = TipoMovimiento.Egreso, Categoria = CategoriaMovimiento.Devolucion,
                IdPedido = idPedido, Monto = monto, ClaveOperacion = clave, Descripcion = $"Devolución pedido #{idPedido} · {motivo.Trim()}" });
            await _context.SaveChangesAsync(); await tx.CommitAsync();
        }

        public async Task<Dictionary<int, decimal>> GetPreciosCostoAsync(IEnumerable<int> idsProductos)
        {
            var ids = idsProductos.Distinct().ToList();
            var recetas = await _context.Recetas.AsNoTracking()
                .Include(r => r.Detalles).ThenInclude(d => d.Insumo)
                .Include(r => r.Detalles).ThenInclude(d => d.SubReceta)
                    .ThenInclude(sr => sr!.Detalles).ThenInclude(d => d.Insumo)
                .Where(r => ids.Contains(r.IdProducto)).ToListAsync();
            await GrafoSubRecetas.CompletarAsync(_context, recetas);
            var costos = recetas.Where(r => r.CostoIngredientesPorUnidad > 0)
                .ToDictionary(r => r.IdProducto, r => Math.Round(r.CostoIngredientesPorUnidad, 4, MidpointRounding.AwayFromZero));
            var idsConReceta = recetas.Select(r => r.IdProducto).ToList();
            var manuales = await _context.Productos.AsNoTracking()
                .Where(p => ids.Contains(p.Id) && !idsConReceta.Contains(p.Id) && p.CostoManual > 0)
                .Select(p => new { p.Id, p.CostoManual }).ToListAsync();
            foreach (var producto in manuales)
                costos[producto.Id] = Math.Round(producto.CostoManual!.Value, 4, MidpointRounding.AwayFromZero);
            return costos;
        }

        private async Task AplicarPrecioDeCostoAsync(Pedido pedido)
        {
            var cliente = await _context.Clientes.FindAsync(pedido.IdCliente);
            if (cliente?.PrecioDeCosto != true) return;
            var costos = await GetPreciosCostoAsync(pedido.Detalles.Select(d => d.IdProducto));
            foreach (var detalle in pedido.Detalles)
            {
                if (!costos.TryGetValue(detalle.IdProducto, out var costo))
                    throw new InvalidOperationException("No se puede cobrar a precio de costo: hay un producto sin costo. Revisá su receta o cargá un costo por unidad si es un producto sin receta.");
                detalle.PrecioUnitario = costo;
            }
            pedido.DescuentoPorcentaje = 0m;
            pedido.MontoTotal = Math.Round(pedido.Detalles.Sum(d => d.Cantidad * d.PrecioUnitario), 0, MidpointRounding.AwayFromZero);
        }

        private async Task AplicarCostoEmpaqueAsync(IEnumerable<DetallePedido> detalles, IReadOnlyDictionary<int, DetallePedido>? originales = null)
        {
            var lineas = detalles.ToList();
            var pendientes = new List<DetallePedido>();
            foreach (var d in lineas)
            {
                if (originales != null && originales.TryGetValue(d.Id, out var anterior) && anterior.IdProducto == d.IdProducto
                    && anterior.IdEmpaque == d.IdEmpaque && anterior.LlevaEtiqueta == d.LlevaEtiqueta)
                {
                    d.CostoEmpaque = anterior.CostoEmpaque;
                    d.MaterialesJson = anterior.MaterialesJson;
                }
                else pendientes.Add(d);
            }
            if (pendientes.Count == 0) return;
            var ids = pendientes.Select(d => d.IdProducto).Distinct().ToArray();
            var productos = await _context.Productos.AsNoTracking().Include(p => p.Materiales)
                .Where(p => ids.Contains(p.Id)).ToDictionaryAsync(p => p.Id);
            var insumoIds = productos.Values.SelectMany(p => p.Materiales).Select(m => m.IdInsumo)
                .Concat(pendientes.Where(d => d.IdEmpaque.HasValue).Select(d => d.IdEmpaque!.Value)).Distinct().ToArray();
            var insumos = await _context.Insumos.AsNoTracking()
                .Where(i => insumoIds.Contains(i.Id) || (i.TipoInsumo == TipoInsumo.Etiqueta && i.Activo))
                .ToDictionaryAsync(i => i.Id);
            foreach (var d in pendientes)
            {
                if (!productos.TryGetValue(d.IdProducto, out var producto)) throw new InvalidOperationException("Producto inexistente.");
                List<MaterialPedidoSnapshot> materiales;
                if (originales != null && originales.TryGetValue(d.Id, out var anterior) && anterior.IdProducto == d.IdProducto)
                {
                    // Conservar los adicionales originales. Solo la bolsa o etiqueta cambiadas se vuelven a cotizar.
                    var anteriores = anterior.Materiales;
                    materiales = anteriores.Where(m => m.Uso == UsoMaterial.Adicional).Select(m => m with {
                        CantidadIncluidaEnBolsa = d.IdEmpaque == m.IdInsumo ? Math.Min(1, m.Cantidad) : 0
                    }).ToList();
                    var cotizacion = new Producto { Materiales = producto.Materiales.Where(m => insumos.TryGetValue(m.IdInsumo, out var i) && i.TipoInsumo == TipoInsumo.Etiqueta).ToList() };
                    var bolsaCambia = anterior.IdEmpaque != d.IdEmpaque || anterior.MaterialesJson == null;
                    var etiquetaCambia = anterior.LlevaEtiqueta != d.LlevaEtiqueta || anterior.MaterialesJson == null;
                    materiales.AddRange(PresentacionProducto.Calcular(cotizacion, insumos,
                        bolsaCambia ? d.IdEmpaque : null, etiquetaCambia && d.LlevaEtiqueta));
                    if (!bolsaCambia) materiales.AddRange(anteriores.Where(m => m.Uso == UsoMaterial.Bolsa));
                    if (!etiquetaCambia) materiales.AddRange(anteriores.Where(m => m.Uso == UsoMaterial.Etiqueta));
                }
                else materiales = PresentacionProducto.Calcular(producto, insumos, d.IdEmpaque, d.LlevaEtiqueta);
                d.CostoEmpaque = materiales.Sum(m => m.Costo);
                d.MaterialesJson = MaterialesPedido.Guardar(materiales);
            }
        }

        public async Task<List<ProduccionProductoDetalle>> GetIngredientesProduccionAsync(IEnumerable<int>? productosExcluidos = null, bool confirmada = false)
        {
            var combinada = await GetProduccionCombinadaAsync(productosExcluidos, confirmada);

            var resultado = new List<ProduccionProductoDetalle>();

            foreach (var item in combinada)
            {
                var receta = await _context.Recetas
                    .Include(r => r.Detalles).ThenInclude(d => d.Insumo)
                    .Include(r => r.Detalles).ThenInclude(d => d.SubReceta)
                    .FirstOrDefaultAsync(r => r.IdProducto == item.IdProducto);

                if (receta == null) continue;

                decimal vecesReceta = (decimal)item.Cantidad / receta.TamanioLote;
                decimal pesoMasaTotal = receta.PesoUnitario * item.Cantidad;

                var ingredientes = new List<ProduccionIngredienteDetalle>();

                foreach (var det in receta.Detalles)
                {
                    if (det.IdInsumo.HasValue && det.Insumo != null
                        && det.Insumo.TipoInsumo == TipoInsumo.Ingrediente)
                    {
                        decimal gramos;
                        string unidad;

                        if (det.PorcentajePanadero.HasValue && receta.SumaPorcentajes > 0)
                        {
                            gramos = (receta.TamanioLote * receta.PesoUnitario
                                      / receta.SumaPorcentajes)
                                     * det.PorcentajePanadero.Value * vecesReceta;
                            unidad = det.Insumo.UnidadBase switch
                            {
                                Panaderia.Models.Enums.UnidadMedida.Mililitros => "ml",
                                Panaderia.Models.Enums.UnidadMedida.Unidades => "u",
                                _ => "g"
                            };
                        }
                        else if (det.CantidadFija.HasValue)
                        {
                            gramos = det.CantidadFija.Value * receta.TamanioLote * vecesReceta;
                            unidad = "u";
                        }
                        else continue;

                        ingredientes.Add(new ProduccionIngredienteDetalle
                        {
                            IdInsumo = det.IdInsumo,
                            Nombre = det.Insumo.Nombre,
                            Gramos = gramos,
                            Unidad = unidad,
                            EsSubReceta = false
                        });
                    }
                    else if (det.IdSubReceta.HasValue && det.SubReceta != null)
                    {
                        if (!det.PorcentajePanadero.HasValue || receta.SumaPorcentajes == 0) continue;

                        decimal gramos = (receta.TamanioLote * receta.PesoUnitario
                                          / receta.SumaPorcentajes)
                                         * det.PorcentajePanadero.Value * vecesReceta;

                        ingredientes.Add(new ProduccionIngredienteDetalle
                        {
                            IdSubReceta = det.IdSubReceta,
                            Nombre = det.SubReceta.Nombre,
                            Gramos = gramos,
                            Unidad = "g",
                            EsSubReceta = true
                        });
                    }
                }

                // Productos estacionales pueden no usar los tipos de masa de los panes habituales.
                // Mantenerlos separados por producto evita agrupar recetas distintas como una misma masa.
                var masa = item.Producto.Masa;
                var masaKey = masa.HasValue
                    ? $"{(int)masa.Value}-{(item.Producto.Variedad.HasValue ? ((int)item.Producto.Variedad.Value).ToString() : "")}"
                    : $"producto-{item.IdProducto}";
                var nombreMasa = masa.HasValue
                    ? masa.Value.ToString() + (item.Producto.Variedad.HasValue ? " " + item.Producto.Variedad.Value.ToString() : "")
                    : item.Producto.NombreVisible;

                resultado.Add(new ProduccionProductoDetalle
                {
                    IdProducto = item.IdProducto,
                    NombreProducto = item.Producto.NombreVisible,
                    MasaKey = masaKey,
                    NombreMasa = nombreMasa,
                    NombreCategoria = item.Producto.Categoria?.Nombre ?? "",
                    ObservacionesElaboracion = item.Producto.ObservacionesElaboracion,
                    CantidadUnidades = item.Cantidad,
                    PesoMasaTotal = pesoMasaTotal,
                    Ingredientes = ingredientes
                });
            }

            return resultado;
        }
    }
}
