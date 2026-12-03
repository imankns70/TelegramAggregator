namespace TelegramAggregator.WebAPI.Models.Dashboard
{
    public class QueueFootbalForiDashboardDto
    {
        public int? Score { get; set; }
        public int Position { get; set; }
        public string Title { get; set; }
        public string Link { get; set; }
        public string PubDate { get; set; }
        public bool IsWithinPublicationWindow { get; set; }
        public string SentAt { get; set; }
        public string InsertTime { get; set; }
        public string Source { get; set; }
        public int SourceId { get; set; }
        public string Status { get; set; }
        public int StatusId { get; set; }
        public string Reason { get; set; }

    }
}
