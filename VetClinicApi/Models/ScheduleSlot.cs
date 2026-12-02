namespace VetClinicApi.Models;

public class ScheduleSlot
{
    public int Id { get; set; }
    public int DoctorId { get; set; }
    public string Date { get; set; } = string.Empty;
    public string Time { get; set; } = string.Empty;
    public bool Available { get; set; } = true;
}