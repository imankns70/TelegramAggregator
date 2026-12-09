namespace TelegramAggregator.WebAPI.Models.LiveBoard
{
    public class LiveBoardSettings
    {
        public bool Enabled { get; set; }
        public long ChannelId { get; set; }
        public int MessageId { get; set; }
        public bool AnimateLiveIndicator { get; set; }
        public const int DefaultLiveRefreshSeconds = 15;
        public const int TodayStatusRefreshSeconds = 20;

        private int _liveRefreshSeconds = DefaultLiveRefreshSeconds;
        public int LiveRefreshSeconds
        {
            get => _liveRefreshSeconds;
            set => _liveRefreshSeconds = Math.Max(DefaultLiveRefreshSeconds, value);
        }
        public int OfflineRefreshMinutes { get; set; } = 5;
    }
}
