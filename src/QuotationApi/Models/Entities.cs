namespace QuotationApi.Models;

public enum QuotationStatus { Draft, Sent, Accepted, Rejected }

public class Quotation
{
    public int Id { get; set; }
    public string CustomerName { get; set; } = "";
    public bool InterState { get; set; }
    public QuotationStatus Status { get; set; } = QuotationStatus.Draft;
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public decimal Subtotal { get; set; }
    public decimal Cgst { get; set; }
    public decimal Sgst { get; set; }
    public decimal Igst { get; set; }
    public decimal Total { get; set; }
    public List<QuotationItem> Items { get; set; } = new();
    public List<ContactLog> ContactLogs { get; set; } = new();
}

public class QuotationItem
{
    public int Id { get; set; }
    public int QuotationId { get; set; }
    public string Description { get; set; } = "";
    public decimal UnitPrice { get; set; }
    public int Quantity { get; set; }
    public decimal GstRate { get; set; }
}

public class ContactLog
{
    public int Id { get; set; }
    public int QuotationId { get; set; }
    public string Note { get; set; } = "";
    public string CreatedBy { get; set; } = "";
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}
