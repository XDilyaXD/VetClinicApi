namespace VetClinicApi.Models;

public class HistoryEntry
{
    public int Id { get; set; }
    public int UserId { get; set; }
    public string Method { get; set; } = string.Empty;
    public string Endpoint { get; set; } = string.Empty;
    public DateTime Timestamp { get; set; } = DateTime.UtcNow;
}