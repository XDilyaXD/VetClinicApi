namespace VetClinicApi.Dtos;

public class MedicalRecordDto
{
    public int PatientId { get; set; }
    public int DoctorId { get; set; }
    public string Complaints { get; set; } = string.Empty;
    public string Diagnosis { get; set; } = string.Empty;
    public string Treatment { get; set; } = string.Empty;
    public string Recommendations { get; set; } = string.Empty;
}