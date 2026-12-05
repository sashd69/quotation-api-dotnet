namespace QuotationApi.Models;

public record ItemDto(string Description, decimal UnitPrice, int Quantity, decimal GstRate = 18m);
public record CreateQuotationRequest(string CustomerName, bool InterState, List<ItemDto> Items);
public record ContactLogRequest(string Note);
public record StatusRequest(QuotationStatus Status);
public record TokenRequest(string Username, string Role);
