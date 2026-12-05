namespace QuotationApi.Services;

public record LineItem(decimal UnitPrice, int Quantity, decimal GstRate);
public record TaxResult(decimal Subtotal, decimal Cgst, decimal Sgst, decimal Igst, decimal Total);

public interface ITaxCalculator
{
    TaxResult Calculate(IEnumerable<LineItem> items, bool interState);
}

/// <summary>GST: IGST for inter-state sales, CGST + SGST (split evenly) for intra-state.</summary>
public class TaxCalculator : ITaxCalculator
{
    public TaxResult Calculate(IEnumerable<LineItem> items, bool interState)
    {
        decimal subtotal = 0, tax = 0;
        foreach (var i in items)
        {
            if (i.UnitPrice < 0 || i.Quantity <= 0 || i.GstRate < 0)
                throw new ArgumentException("Invalid line item.");
            var taxable = i.UnitPrice * i.Quantity;
            subtotal += taxable;
            tax += Math.Round(taxable * i.GstRate / 100m, 2, MidpointRounding.AwayFromZero);
        }

        if (interState)
            return new TaxResult(subtotal, 0, 0, tax, subtotal + tax);

        var cgst = Math.Round(tax / 2m, 2, MidpointRounding.AwayFromZero);
        var sgst = tax - cgst;
        return new TaxResult(subtotal, cgst, sgst, 0, subtotal + tax);
    }
}
