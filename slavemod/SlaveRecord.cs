namespace SlaveSystemPlus
{
    public sealed class SlaveRecord
    {
        public const string WorkingStatus = "Working";
        public const string ForSaleStatus = "ForSale";

        public string Id { get; set; } = string.Empty;
        public string DisplayName { get; set; } = string.Empty;
        public string SourceTroopId { get; set; } = string.Empty;
        public string HeroId { get; set; } = string.Empty;
        public string CultureId { get; set; } = string.Empty;
        public string SettlementId { get; set; } = string.Empty;
        public string Status { get; set; } = WorkingStatus;

        public bool IsHero { get; set; }

        public float Spirit { get; set; } = 20;
        public float Fear { get; set; } = 40;
        public float Loyalty = 10;
        public int FreedomSavings;
    }
}