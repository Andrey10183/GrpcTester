using Grpc.Core;

namespace GrpcTester.Server.Services;

public sealed class CatalogService : GrpcTester.Server.CatalogService.CatalogServiceBase
{
    private static readonly List<Product> Products =
    [
        new() { Id = 101, Name = "Mechanical Keyboard", Description = "Compact 75% keyboard", Price = 129.95, InStock = true, Tags = { "electronics", "peripherals" } },
        new() { Id = 102, Name = "USB-C Hub", Description = "Seven port adapter", Price = 48.50, InStock = true, Tags = { "electronics", "accessories" } },
        new() { Id = 103, Name = "Desk Lamp", Description = "Adjustable LED lamp", Price = 36.00, InStock = false, Tags = { "home", "lighting" } }
    ];

    public override Task<GetProductResponse> GetProduct(GetProductRequest request, ServerCallContext context)
    {
        var product = Products.FirstOrDefault(x => x.Id == request.Id);
        var response = new GetProductResponse { Found = product is not null };
        if (product is not null) response.Product = product.Clone();
        return Task.FromResult(response);
    }

    public override Task<ListProductsResponse> ListProducts(ListProductsRequest request, ServerCallContext context)
    {
        var filtered = string.IsNullOrWhiteSpace(request.Category)
            ? Products
            : Products.Where(p => p.Tags.Any(t => t.Contains(request.Category, StringComparison.OrdinalIgnoreCase))).ToList();
        var pageSize = Math.Clamp(request.PageSize == 0 ? 20 : request.PageSize, 1, 100);
        var page = Math.Max(0, request.Page);
        return Task.FromResult(new ListProductsResponse
        {
            TotalCount = filtered.Count,
            Page = page,
            Products = { filtered.Skip(page * pageSize).Take(pageSize).Select(p => p.Clone()) }
        });
    }

    public override Task<CreateProductResponse> CreateProduct(CreateProductRequest request, ServerCallContext context)
    {
        var product = new Product { Id = Products.Max(p => p.Id) + 1, Name = request.Name, Description = request.Description, Price = request.Price, InStock = true };
        product.Tags.AddRange(request.Tags);
        Products.Add(product);
        return Task.FromResult(new CreateProductResponse { Product = product.Clone(), Message = "Product created" });
    }
}
