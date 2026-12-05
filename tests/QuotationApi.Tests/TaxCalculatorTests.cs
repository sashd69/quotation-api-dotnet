using QuotationApi.Services;
using Xunit;

namespace QuotationApi.Tests;

public class TaxCalculatorTests
{
    private readonly TaxCalculator _calc = new();

    [Fact]
    public void IntraState_SplitsGstIntoCgstAndSgst()
    {
        var r = _calc.Calculate(new[] { new LineItem(1000m, 2, 18m) }, interState: false);
        Assert.Equal(2000m, r.Subtotal);
        Assert.Equal(180m, r.Cgst);
        Assert.Equal(180m, r.Sgst);
        Assert.Equal(0m, r.Igst);
        Assert.Equal(2360m, r.Total);
    }

    [Fact]
    public void InterState_UsesIgstOnly()
    {
        var r = _calc.Calculate(new[] { new LineItem(1000m, 2, 18m) }, interState: true);
        Assert.Equal(360m, r.Igst);
        Assert.Equal(0m, r.Cgst);
        Assert.Equal(0m, r.Sgst);
        Assert.Equal(2360m, r.Total);
    }

    [Fact]
    public void MixedRates_AreTaxedPerLine()
    {
        var items = new[] { new LineItem(100m, 1, 5m), new LineItem(200m, 1, 18m) };
        var r = _calc.Calculate(items, interState: true);
        Assert.Equal(300m, r.Subtotal);
        Assert.Equal(41m, r.Igst);   // 5 + 36
        Assert.Equal(341m, r.Total);
    }

    [Fact]
    public void OddPaise_SplitStillSumsToTotalTax()
    {
        var r = _calc.Calculate(new[] { new LineItem(0.05m, 1, 18m) }, interState: false); // tax = 0.01
        Assert.Equal(r.Cgst + r.Sgst, 0.01m);
    }

    [Theory]
    [InlineData(-1, 1, 18)]
    [InlineData(10, 0, 18)]
    [InlineData(10, 1, -5)]
    public void InvalidLines_Throw(decimal price, int qty, decimal rate)
    {
        Assert.Throws<ArgumentException>(() =>
            _calc.Calculate(new[] { new LineItem(price, qty, rate) }, false));
    }
}
