namespace Panaderia.Models.DTOs;

public record TotalesPedidosSemana(
    DateOnly InicioSemana,
    int CantidadPedidos,
    int Moldes,
    int Campos,
    int Bolsas,
    int BolsasPapel)
{
    public DateOnly FinSemana => InicioSemana.AddDays(6);
    public IReadOnlyList<ProductoPedidoSemana> Productos { get; init; } = [];
    public int TotalUnidades => Productos.Sum(p => p.CantidadTotal);
}

public record ProductoPedidoSemana(int IdProducto, string Categoria, string NombreProducto, string? Formato, string? Tamano, int CantidadTotal);
