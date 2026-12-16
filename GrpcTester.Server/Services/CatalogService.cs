using Grpc.Core;

namespace GrpcTester.Server.Services;

public sealed class CatalogService : GrpcTester.Server.CatalogService.CatalogServiceBase
{
    private static readonly Lock ProductsLock = new();
    private static readonly List<Product> Products =
    [
        new() { Id = 101, Name = "Mechanical Keyboard", Description = "Compact 75% keyboard", Price = 129.95, InStock = true, Tags = { "electronics", "peripherals" } },
        new() { Id = 102, Name = "USB-C Hub", Description = "Seven port adapter", Price = 48.50, InStock = true, Tags = { "electronics", "accessories" } },
        new() { Id = 103, Name = "Desk Lamp", Description = "Adjustable LED lamp", Price = 36.00, InStock = false, Tags = { "home", "lighting" } }
    ];

    public override Task<GetProductResponse> GetProduct(GetProductRequest request, ServerCallContext context)
    {
        lock (ProductsLock)
        {
            var product = Products.FirstOrDefault(x => x.Id == request.Id);
            var response = new GetProductResponse { Found = product is not null };
            if (product is not null) response.Product = product.Clone();
            return Task.FromResult(response);
        }
    }

    public override Task<ListProductsResponse> ListProducts(ListProductsRequest request, ServerCallContext context)
    {
        var pageSize = Math.Clamp(request.PageSize == 0 ? 20 : request.PageSize, 1, 100);
        var page = Math.Max(0, request.Page);
        var offset = (long)page * pageSize;
        lock (ProductsLock)
        {
            var filtered = string.IsNullOrWhiteSpace(request.Category)
                ? Products
                : Products.Where(p => p.Tags.Any(t => t.Contains(request.Category, StringComparison.OrdinalIgnoreCase))).ToList();
            var response = new ListProductsResponse { TotalCount = filtered.Count, Page = page };
            if (offset < filtered.Count)
                response.Products.AddRange(filtered.Skip((int)offset).Take(pageSize).Select(p => p.Clone()));
            return Task.FromResult(response);
        }
    }

    public override Task<CreateProductResponse> CreateProduct(CreateProductRequest request, ServerCallContext context)
    {
        var product = new Product { Name = request.Name, Description = request.Description, Price = request.Price, InStock = true };
        product.Tags.AddRange(request.Tags);
        lock (ProductsLock)
        {
            product.Id = Products.Max(p => p.Id) + 1;
            Products.Add(product);
            return Task.FromResult(new CreateProductResponse { Product = product.Clone(), Message = "Product created" });
        }
    }
}
