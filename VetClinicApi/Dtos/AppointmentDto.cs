namespace VetClinicApi.Dtos;

public class AppointmentDto
{
    public int DoctorId { get; set; }
    public int PatientId { get; set; }
    public string Date { get; set; } = string.Empty;
    public string Time { get; set; } = string.Empty;
    public string Complaints { get; set; } = string.Empty;
}