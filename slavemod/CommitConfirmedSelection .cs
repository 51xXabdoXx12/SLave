using System;
using System.Collections.Generic;
using TaleWorlds.CampaignSystem;
using TaleWorlds.Core;
using TaleWorlds.SaveSystem;

internal sealed class SlaveLedgerBehavior : CampaignBehaviorBase
{
    // قيمة تجريبية قابلة للموازنة؛ تعني ذهبًا لكل أسير في اليوم.
    internal const int GoldPerSlavePerDay = 5;

    private List<string> _settlementIds = new List<string>();
    private List<string> _troopIds = new List<string>();
    private List<int> _counts = new List<int>();

    internal static SlaveLedgerBehavior Current { get; private set; }

    public SlaveLedgerBehavior()
    {
        Current = this;
    }

    public override void RegisterEvents()
    {
        // لا نسجل تحويلًا تلقائيًا للأسرى.
    }

    public override void SyncData(IDataStore dataStore)
    {
        dataStore.SyncData("BBP_SlaveSettlementIds", ref _settlementIds);
        dataStore.SyncData("BBP_SlaveTroopIds", ref _troopIds);
        dataStore.SyncData("BBP_SlaveCounts", ref _counts);

        if (_settlementIds == null) _settlementIds = new List<string>();
        if (_troopIds == null) _troopIds = new List<string>();
        if (_counts == null) _counts = new List<int>();

        // إبقاء القوائم المتوازية متناسقة عند التحميل.
        int length = Math.Min(_settlementIds.Count,
                     Math.Min(_troopIds.Count, _counts.Count));

        if (_settlementIds.Count > length)
            _settlementIds.RemoveRange(length, _settlementIds.Count - length);
        if (_troopIds.Count > length)
            _troopIds.RemoveRange(length, _troopIds.Count - length);
        if (_counts.Count > length)
            _counts.RemoveRange(length, _counts.Count - length);
    }

    // استدعِ هذا فقط بعد أن يؤكد اللاعب اختيار الأسرى.
    public void AddConfirmedSelection(
        string settlementId,
        CharacterObject troop,
        int selectedCount)
    {
        if (string.IsNullOrEmpty(settlementId) ||
            troop == null ||
            selectedCount <= 0)
            return;

        string troopId = troop.StringId;

        for (int i = 0; i < _counts.Count; i++)
        {
            if (_settlementIds[i] == settlementId &&
                _troopIds[i] == troopId)
            {
                _counts[i] += selectedCount;
                return;
            }
        }

        _settlementIds.Add(settlementId);
        _troopIds.Add(troopId);
        _counts.Add(selectedCount);
    }

    public void CommitConfirmedSelection(
        string settlementId,
        IEnumerable<KeyValuePair<CharacterObject, int>> confirmedPicks)
    {
        if (confirmedPicks == null)
            return;

        foreach (KeyValuePair<CharacterObject, int> pick in confirmedPicks)
            AddConfirmedSelection(settlementId, pick.Key, pick.Value);
    }

    public int CountAt(string settlementId)
    {
        if (string.IsNullOrEmpty(settlementId))
            return 0;

        int total = 0;
        for (int i = 0; i < _counts.Count; i++)
        {
            if (_settlementIds[i] == settlementId)
                total += Math.Max(0, _counts[i]);
        }

        return total;
    }

    public int GetDailyIncomeFor(Clan clan)
    {
        // هذا المثال يسجل أسرى اللاعب فقط.
        if (clan == null || clan != Clan.PlayerClan)
            return 0;

        int total = 0;
        for (int i = 0; i < _counts.Count; i++)
            total += Math.Max(0, _counts[i]);

        return total * GoldPerSlavePerDay;
    }
}