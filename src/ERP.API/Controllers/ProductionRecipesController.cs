using System.Data;
using ERP.API.Common;
using ERP.Domain.Entities;
using ERP.Infrastructure.Persistence;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace ERP.API.Controllers;

[ApiController]
[Route("api/production/boms")]
[RequirePolicy("TierUserOrAdmin")]
public sealed class ProductionRecipesController(ErpDbContext db) : ControllerBase
{
    public sealed record MaterialRequest(string Sku, decimal QuantityPerUnit, decimal UnitCost, decimal WastePercent);
    public sealed record RecipeRequest(string Code, string OutputProductCode, int EstimatedMinutes, bool IsActive, List<MaterialRequest> Ingredients);

    [HttpGet]
    public async Task<IActionResult> List(CancellationToken token)
    {
        var recipes = await db.ProductionRecipes.AsNoTracking().Include(r => r.OutputProduct)
            .Include(r => r.Materials).ThenInclude(m => m.Product).OrderBy(r => r.Code).ToListAsync(token);
        return Ok(recipes.Select(Map));
    }

    [HttpPost]
    public async Task<IActionResult> Create(RecipeRequest request, CancellationToken token)
    {
        var code = request.Code.Trim().ToUpperInvariant();
        var outputCode = request.OutputProductCode.Trim().ToUpperInvariant();
        if (code.Length is 0 or > 30 || outputCode.Length is 0 or > 30 || request.EstimatedMinutes < 0 ||
            request.Ingredients.Count is 0 or > 100 || request.Ingredients.Any(i =>
                string.IsNullOrWhiteSpace(i.Sku) || i.Sku.Trim().Length > 30 ||
                i.QuantityPerUnit <= 0 || i.QuantityPerUnit > 1_000_000_000m || decimal.Round(i.QuantityPerUnit, 3) != i.QuantityPerUnit ||
                i.UnitCost < 0 || i.UnitCost > 1_000_000_000m || decimal.Round(i.UnitCost, 2) != i.UnitCost ||
                i.WastePercent is < 0 or > 100 || decimal.Round(i.WastePercent, 2) != i.WastePercent))
            return BadRequest("Reçete kodunu, stok kodlarını, miktarları, maliyetleri ve fire oranlarını kontrol edin.");

        var materialCodes = request.Ingredients.Select(i => i.Sku.Trim().ToUpperInvariant()).ToArray();
        if (materialCodes.Contains(outputCode) || materialCodes.Distinct().Count() != materialCodes.Length)
            return BadRequest("Mamul ve hammadde kodları birbirinden farklı olmalıdır.");

        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, token);
        if (await db.ProductionRecipes.AnyAsync(r => r.Code == code, token))
            return Conflict("Reçete kodu zaten kullanılıyor.");

        var requiredCodes = materialCodes.Append(outputCode).ToArray();
        var products = await db.Products.Where(p => requiredCodes.Contains(p.Code.ToUpper())).ToListAsync(token);
        var byCode = products.ToLookup(p => p.Code.ToUpperInvariant());
        if (requiredCodes.Any(key => byCode[key].Count() != 1))
            return BadRequest("Her stok kodu tek bir kayıtlı ürünle eşleşmelidir.");
        var output = byCode[outputCode].Single();
        var recipe = new ProductionRecipe
        {
            Code = code, OutputProductId = output.Id, OutputProduct = output,
            EstimatedMinutes = request.EstimatedMinutes, IsActive = request.IsActive,
            Materials = request.Ingredients.Select((item, index) =>
            {
                var product = byCode[materialCodes[index]].Single();
                return new ProductionRecipeMaterial
                {
                    ProductId = product.Id, Product = product, QuantityPerUnit = item.QuantityPerUnit,
                    UnitCost = item.UnitCost, WastePercent = item.WastePercent
                };
            }).ToList()
        };
        db.ProductionRecipes.Add(recipe);
        await db.SaveChangesAsync(token);
        await transaction.CommitAsync(token);
        return StatusCode(StatusCodes.Status201Created, Map(recipe));
    }

    private static object Map(ProductionRecipe recipe) => new
    {
        recipe.Id, recipe.Code, outputProductCode = recipe.OutputProduct.Code,
        productName = recipe.OutputProduct.Name, outputUnit = recipe.OutputProduct.Unit,
        recipe.EstimatedMinutes, recipe.IsActive,
        unitProductionCost = decimal.Round(recipe.Materials.Sum(m => m.QuantityPerUnit * m.UnitCost * (1 + m.WastePercent / 100)), 2),
        ingredients = recipe.Materials.Select(m => new
        {
            productId = m.ProductId, sku = m.Product.Code, materialName = m.Product.Name, unit = m.Product.Unit,
            m.QuantityPerUnit, m.UnitCost, m.WastePercent
        })
    };
}
