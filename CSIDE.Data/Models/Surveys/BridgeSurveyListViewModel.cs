using NodaTime;

namespace CSIDE.Data.Models.Surveys
{
    public class BridgeSurveyListViewModel
    {
        public int Id { get; set; }
        public int InfrastructureItemId { get; set; }
        public string? ParishName { get; set; }
        public int? MaintenanceTeamId { get; set; }
        public string? MaintenanceTeamName { get; set; }
        public string? SurveyorName { get; set; }
        public Instant StartDate { get; set; }
        public Instant? EndDate { get; set; }
        public SurveyStatus Status { get; set; }
    }
}
