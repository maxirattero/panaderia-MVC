using System.Security.Claims;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Panaderia.Models.Data;
using Panaderia.MVC.Controllers;
using Panaderia.Services.Implementations;
using Panaderia.Services.Interfaces;

static class Preview
{
    public static async Task RunAsync(string connection, Func<HttpClient, Task>? comprobar = null)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions {
            ApplicationName = typeof(PedidoController).Assembly.GetName().Name,
            ContentRootPath = Path.GetFullPath("Panaderia.MVC"), EnvironmentName = "Production"
        });
        builder.WebHost.UseUrls(comprobar == null ? "http://127.0.0.1:5087" : "http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Services.AddControllersWithViews().AddApplicationPart(typeof(PedidoController).Assembly);
        builder.Services.AddDataProtection().UseEphemeralDataProtectionProvider();
        builder.Services.AddAuthorization();
        builder.Services.AddDbContext<PanaderiaContext>(o => o.UseNpgsql(connection));
        builder.Services.AddScoped<IPedidoService, PedidoService>();
        builder.Services.AddScoped<IProductoService, ProductoService>();
        builder.Services.AddScoped<IClienteService, ClienteService>();
        builder.Services.AddScoped<IInsumoService, InsumoService>();
        builder.Services.AddScoped<IProveedorService, ProveedorService>();
        builder.Services.AddScoped<ICompraService, CompraService>();
        builder.Services.AddScoped<IRecetaService, RecetaService>();
        builder.Services.AddScoped<ISubRecetaService, SubRecetaService>();
        builder.Services.AddScoped<ICategoriaService, CategoriaService>();
        builder.Services.AddScoped<IFormatoService, FormatoService>();
        builder.Services.AddScoped<ITamanoService, TamanoService>();
        builder.Services.AddScoped<IEtiquetaService, EtiquetaService>();
        await using var app = builder.Build();
        // Igual que en producción, los controles numéricos HTML envían el punto decimal.
        var cultura = System.Globalization.CultureInfo.InvariantCulture;
        app.UseRequestLocalization(new RequestLocalizationOptions {
            DefaultRequestCulture = new Microsoft.AspNetCore.Localization.RequestCulture(cultura),
            SupportedCultures = [cultura], SupportedUICultures = [cultura]
        });
        app.UseStaticFiles();
        // Identidad exclusiva del servidor de pruebas local, nunca del host real.
        app.Use(async (ctx, next) => {
            ctx.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "local-admin"), new Claim(ClaimTypes.Role, "Admin")], "Test"));
            await next();
        });
        app.UseRouting();
        app.UseAuthorization();
        app.MapControllerRoute("default", "{controller=Pedido}/{action=Create}/{id?}");
        if (comprobar != null)
        {
            await app.StartAsync();
            using var cliente = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
            try { await comprobar(cliente); }
            finally { await app.StopAsync(); }
            return;
        }
        Console.WriteLine("Vista previa local: http://127.0.0.1:5087/Pedido/Create");
        await app.RunAsync();
    }
}
