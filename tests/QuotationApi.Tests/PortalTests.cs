using QuotationApi;
using QuotationApi.Services;
using Xunit;

namespace QuotationApi.Tests;

public class PortalTests
{
    [Fact]
    public void Password_hash_verifies_only_the_right_password()
    {
        var hash = PasswordHasher.Hash("password123");
        Assert.True(PasswordHasher.Verify("password123", hash));
        Assert.False(PasswordHasher.Verify("password124", hash));
        Assert.DoesNotContain("password123", hash);
    }

    [Fact]
    public void Same_password_gets_a_different_hash_each_time()
    {
        Assert.NotEqual(PasswordHasher.Hash("password123"), PasswordHasher.Hash("password123"));
    }

    [Theory]
    [InlineData(0, "Zero Rupees Only")]
    [InlineData(14750, "Fourteen Thousand Seven Hundred Fifty Rupees Only")]
    [InlineData(716825, "Seven Lakh Sixteen Thousand Eight Hundred Twenty Five Rupees Only")]
    [InlineData(10000000, "One Crore Rupees Only")]
    public void Amounts_are_written_in_the_Indian_system(int amount, string expected)
    {
        Assert.Equal(expected, PortalEndpoints.RupeesInWords(amount));
    }
}
