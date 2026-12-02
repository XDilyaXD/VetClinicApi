namespace VetClinicApi.Models;

public class Owner
{
    public int Id { get; set; }
    public int? UserId { get; set; } 
    public string FullName { get; set; } = string.Empty;
    public string Phone { get; set; } = string.Empty;
    public string Email { get; set; } = string.Empty;
    public string Address { get; set; } = string.Empty;
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public List<Patient> Patients { get; set; } = new();
}