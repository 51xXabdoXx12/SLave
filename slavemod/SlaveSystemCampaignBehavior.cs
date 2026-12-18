using HarmonyLib;
using SlaveSystemPlus;
using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;
using TaleWorlds.CampaignSystem;
using TaleWorlds.CampaignSystem.Actions;
using TaleWorlds.CampaignSystem.CharacterDevelopment;
using TaleWorlds.CampaignSystem.Conversation;
using TaleWorlds.CampaignSystem.Conversation.Persuasion;
using TaleWorlds.CampaignSystem.Encounters;
using TaleWorlds.CampaignSystem.GameComponents;
using TaleWorlds.CampaignSystem.GameMenus;
using TaleWorlds.CampaignSystem.GameState;
using TaleWorlds.CampaignSystem.Party;
using TaleWorlds.CampaignSystem.Party.PartyComponents;
using TaleWorlds.CampaignSystem.Roster;
using TaleWorlds.CampaignSystem.Settlements;
using TaleWorlds.Core;
using TaleWorlds.Core.ImageIdentifiers;
using TaleWorlds.Library;
using TaleWorlds.Localization;
using TaleWorlds.ObjectSystem;
using static CarrierSlaveEscortMapVisualLifecyclePatch;
using static TaleWorlds.CampaignSystem.Party.MobileParty;
namespace SlaveSystemPlus
{
    public sealed class SlaveSystemCampaignBehavior : CampaignBehaviorBase
    {
        private const string SaveKey = "SlaveSystemPlus_Slaves_V2";
        private const string ConditionsCooldownSaveKey =
            "SlaveSystemPlus_ConditionsCooldown_V1";
        private const string PersuasionAttemptsSaveKey =
            "SlaveSystemPlus_LeaderPersuasionAttempts_V1";
        private const string NpcTransportSaveKey =
    "SlaveSystemPlus_NpcCaptiveTransports_V1";
        private const string NpcTransportRefundSaveKey =
            "SlaveSystemPlus_NpcTransportRefund_V1";
        private static void TakePrisonerSilently(
    PartyBase destinationParty,
    Hero captive)
        {
            using (CarrierTransferNotificationScope.Begin())
            {
                TakePrisonerAction.Apply(destinationParty, captive);
            }
        }
        private bool _npcSaleFromPartyTroops;
        private enum NpcTransportPhase
        {
            Outbound = 0,
            ReturningAfterTake = 1,
            ReturningForRefund = 2
        }


        private sealed class NpcTransportOrder
        {
            public string PartyId;
            public string SellerSettlementId;
            public string DestinationSettlementId;
            public string CaptainHeroId;
            public NpcTransportPhase Phase;
            public int PurchasePrice;
            public int TransportFee;
            public int TotalCaptives;
            public bool IsAutonomousTrader;
            public bool PendingRefundAtSellerArrival;
            public bool PendingDeliveryAtDestination;
            public int DeliveryRetryCount;
            public string OriginKingdomId;
            public bool IsYardTransfer;
            public bool CompletionInProgress;
        }

        private readonly List<NpcTransportOrder> _npcTransportOrders =
            new List<NpcTransportOrder>();

        private int _pendingTransportRefund;
        private const int ConditionsCooldownDays = 7;
        private const int ConditionsCostBase = 500;
        private const int ConditionsCostPerSlave = 100;
        private const int ConditionsCostCap = 3000;

        private const int NpcTransportBaseFee = 2000;
        private const int DialoguePriority = 1000;
        private const float MaxLoyaltyPersuasionBonus = 0.15f; // قيمة ابتدائية
        private const float MaxFearPersuasionPenalty = 0.15f;  // قيمة ابتدائية
        private enum TransferMode
        {
            EnslaveLords,
            EnslaveRegulars,
            WithdrawWorkers,
            BuyNpcCaptives,
            BuyNpcTraderCaptives,
            WithdrawWorkersToPrisoners,
            SellYardSlaves,
            TransportYardSlaves,
            SellNpcPrisoners
        }

        private string _transferPartyId;
        private const int NpcTraderFoodDays = 30;
        private const string YardTransitMarkerPrefix =
    "__SSP_YARD_TRANSPORT__";

        private static string GetYardTransitMarker(string partyId)
        {
            return YardTransitMarkerPrefix + (partyId ?? string.Empty);
        }
        private static bool IsMountedRegularTroop(CharacterObject character)
        {
            return character != null &&
                   !character.IsHero &&
                   character.IsMounted;
        }

        private static bool ContainsMountedRegularTroop(
            IDictionary<CharacterObject, int> selected)
        {
            return selected != null &&
                   selected.Any(entry =>
                       entry.Value > 0 &&
                       IsMountedRegularTroop(entry.Key));
        }

        private static bool HasDisplayableNpcMarketName(
            CharacterObject character)
        {
            if (character == null ||
                string.IsNullOrWhiteSpace(character.StringId) ||
                character.Name == null)
            {
                return false;
            }

            string name = character.Name.ToString();

            if (string.IsNullOrWhiteSpace(name))
                return false;

            name = name.Trim();

            if (string.Equals(
                    name,
                    character.StringId,
                    StringComparison.OrdinalIgnoreCase) ||
                name.IndexOf("{=", StringComparison.Ordinal) >= 0 ||
                name.IndexOf(
                    "NPCCharacter",
                    StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return false;
            }

            bool looksLikeInternalId =
                name.IndexOfAny(new[] { '_', '.' }) >= 0 &&
                name.All(characterInName =>
                    char.IsLetterOrDigit(characterInName) ||
                    characterInName == '_' ||
                    characterInName == '.' ||
                    characterInName == '-');

            return !looksLikeInternalId;
        }

        private static HashSet<string> GetNormalTroopTreeIds(
            CultureObject culture)
        {
            HashSet<string> ids =
                new HashSet<string>(StringComparer.Ordinal);

            if (culture == null ||
                string.IsNullOrEmpty(culture.StringId))
            {
                return ids;
            }

            AddNormalTroopTreeIds(
                culture.BasicTroop,
                culture.StringId,
                ids);

            AddNormalTroopTreeIds(
                culture.EliteBasicTroop,
                culture.StringId,
                ids);

            return ids;
        }

        private static void AddNormalTroopTreeIds(
            CharacterObject troop,
            string cultureId,
            HashSet<string> ids)
        {
            if (troop == null ||
                string.IsNullOrEmpty(troop.StringId) ||
                troop.Culture == null ||
                troop.Culture.StringId != cultureId ||
                ids == null ||
                !ids.Add(troop.StringId))
            {
                return;
            }

            if (troop.UpgradeTargets == null)
                return;

            foreach (CharacterObject upgrade in troop.UpgradeTargets)
            {
                AddNormalTroopTreeIds(
                    upgrade,
                    cultureId,
                    ids);
            }
        }

        private static bool IsNormalFootTroop(
            CharacterObject character)
        {
            // استثناء وحدة العبد الخاصة: غير راكبة ومطابقة لثقافتها.
            if (IsSlaveSystemTroop(character))
                return true;

            if (character == null ||
                character.IsHero ||
                character.IsTemplate ||
                character.IsMounted ||
                string.IsNullOrEmpty(character.StringId) ||
                character.Culture == null)
            {
                return false;
            }

            HashSet<string> treeIds =
                GetNormalTroopTreeIds(character.Culture);

            return treeIds.Contains(character.StringId);
        }
        private static bool IsNpcMarketRestockCandidate(
            CharacterObject character)
        {
            return IsSlaveSystemTroop(character) &&
                   HasDisplayableNpcMarketName(character);
        }

        private static bool IsNpcMarketRestockCandidate(
            CharacterObject character,
            CultureObject culture)
        {
            if (culture == null ||
                !IsNpcMarketRestockCandidate(character) ||
                character.Culture == null)
            {
                return false;
            }

            if (string.Equals(
                    character.Culture.StringId,
                    culture.StringId,
                    StringComparison.Ordinal))
            {
                return true;
            }

            // الوحدات الاحتياطية بدون ثقافة تُستخدم فقط عندما لا يتعرف
            // المود على ثقافة السوق (مثل ممالك أضافتها مودات أخرى).
            return IsFallbackSlaveTroop(character) &&
                   GetGeneratedSlaveTroop(culture) == null;
        }

        private static TextObject MountedTroopRestrictionText()
        {
            return T(
                "SSP_MOUNTED_TROOPS_RESTRICTED",
                "Mounted troops are not eligible for this transaction.");
        }

        private static bool IsSellableYardRecord(SlaveRecord record)
        {
            if (record == null ||
                record.Status != SlaveRecord.WorkingStatus ||
                string.IsNullOrEmpty(record.SourceTroopId))
            {
                return false;
            }

            CharacterObject character =
                CharacterObject.Find(record.SourceTroopId);

            if (character == null)
                return false;

            if (character.IsHero)
            {
                return character.HeroObject != null &&
                       character.HeroObject.IsAlive;
            }

            return !record.IsHero &&
                   !IsMountedRegularTroop(character);
        }
        private readonly List<SlaveRecord> _slaves =
            new List<SlaveRecord>();

        private readonly Dictionary<string, int> _lastConditionsDayBySettlement =
            new Dictionary<string, int>();

        private List<string> _attemptedLeaderIds =
            new List<string>();

        private readonly Random _random = new Random();

        private string _returnMenuId = "town_backstreet";
        private string _transferSettlementId;
        private string _activeSlaveLeaderId;

        private TroopRoster _transferSnapshot;
        private TransferMode _transferMode;
        private bool _transferHeroesOnly;

        private PersuasionOptionArgs[] _slavePersuasionOptions;
        private string _slavePersuasionHeroId;
        private bool _slavePersuasionRunning;
        private int _slavePersuasionStage;

        internal static readonly HashSet<PersuasionOptionArgs>
            ActiveSlavePersuasionOptions =
                new HashSet<PersuasionOptionArgs>();

        internal static readonly Dictionary<PersuasionOptionArgs, float>
            ActiveSlavePersuasionChances =
                new Dictionary<PersuasionOptionArgs, float>();

        private static readonly string[] SlaveArgumentTexts =
        {
    "{=SSP_SLAVE_PERSUASION_ARG_01}A lord of your standing should not languish in these pens.",
    "{=SSP_SLAVE_PERSUASION_ARG_02}You have endured the chains. Put that resolve to use in my service.",
    "{=SSP_SLAVE_PERSUASION_ARG_03}Swear service to me, and let your deeds earn you a place beneath my banner.",
    "{=SSP_SLAVE_PERSUASION_ARG_04}Serve me willingly, and I will free you from these chains.",
    "{=SSP_SLAVE_PERSUASION_ARG_05}Your skill is worth more than the iron upon you.",
    "{=SSP_SLAVE_PERSUASION_ARG_06}A lord should choose his own road, not be led by a master.",
    "{=SSP_SLAVE_PERSUASION_ARG_07}Serve beside my men, and you will have allies rather than jailers.",
    "{=SSP_SLAVE_PERSUASION_ARG_08}There is glory and gold to be won in my service.",
    "{=SSP_SLAVE_PERSUASION_ARG_09}Your past need not decide what you become.",
    "{=SSP_SLAVE_PERSUASION_ARG_10}Your knowledge could protect my people and strengthen my realm.",
    "{=SSP_SLAVE_PERSUASION_ARG_11}Those in my service will judge you by your deeds from this day on.",
    "{=SSP_SLAVE_PERSUASION_ARG_12}Your captors have no claim upon your honor.",
    "{=SSP_SLAVE_PERSUASION_ARG_13}Come. There is a place for you in my service.",
    "{=SSP_SLAVE_PERSUASION_ARG_14}You have lived this long by seizing your chances. Seize this one.",
    "{=SSP_SLAVE_PERSUASION_ARG_15}Give me your oath, and I will offer you a new beginning.",
    "{=SSP_SLAVE_PERSUASION_ARG_16}Choose your own path. Serve under my banner."
};

        public override void RegisterEvents()
        {
            CampaignEvents.OnSessionLaunchedEvent
                .AddNonSerializedListener(this, OnSessionLaunched);

            CampaignEvents.DailyTickSettlementEvent
                .AddNonSerializedListener(this, OnDailyTickSettlement);
            CampaignEvents.SettlementEntered
    .AddNonSerializedListener(this, OnNpcTransportSettlementEntered);

            CampaignEvents.MobilePartyDestroyed
                .AddNonSerializedListener(this, OnNpcTransportPartyDestroyed);
            CampaignEvents.TickEvent.AddNonSerializedListener(
    this,
    CarrierSlaveEscortMapVisualPatch.TickAll);

            CampaignEvents.TickEvent.AddNonSerializedListener(
    this,
    TickTransportOrders);
            CampaignEvents.OnPlayerBattleEndEvent.AddNonSerializedListener(
    this,
    battle => QueueCarrierBattleThanks(battle));

            CampaignEvents.TickEvent.AddNonSerializedListener(
                this,
                TickPendingCarrierBattleThanks);
        }
        private static bool DidDefendersWin(object mapEvent)
        {
            if (mapEvent == null)
                return false;

            object defenderSide =
                ReadRuntimeMember(mapEvent, "DefenderSide");

            object winner =
                ReadRuntimeMember(mapEvent, "Winner");

            if (winner == null)
                winner = ReadRuntimeMember(mapEvent, "WinningSide");

            if (winner == null)
                winner = ReadRuntimeMember(mapEvent, "WinnerParty");

            if (winner == null)
                return false;

            if (ReferenceEquals(winner, defenderSide))
                return true;

            PartyBase winnerParty = winner as PartyBase;

            if (winnerParty == null)
            {
                winnerParty =
                    ReadRuntimeMember(winner, "Party") as PartyBase;
            }

            if (winnerParty != null)
            {
                return GetMapEventSideParties(
                    mapEvent,
                    "DefenderSide").Contains(winnerParty);
            }

            string winnerName = winner.ToString();

            return string.Equals(
                       winnerName,
                       "Defender",
                       StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(
                       winnerName,
                       "DefenderSide",
                       StringComparison.OrdinalIgnoreCase) ||
                   winnerName.EndsWith(
                       ".Defender",
                       StringComparison.OrdinalIgnoreCase) ||
                   winnerName.EndsWith(
                       ".DefenderSide",
                       StringComparison.OrdinalIgnoreCase);
        }
        private void QueueCarrierBattleThanks(object mapEvent)
        {
            if (mapEvent == null ||
                MobileParty.MainParty == null ||
                MobileParty.MainParty.Party == null)
            {
                return;
            }
            if (!DidDefendersWin(mapEvent))
                return;
            HashSet<PartyBase> defenders =
                GetMapEventSideParties(mapEvent, "DefenderSide");

            // إذا لم يكن اللاعب في جهة المدافعين، فهو لم يساعد الناقل في الدفاع.
            if (!defenders.Contains(MobileParty.MainParty.Party))
                return;

            foreach (NpcTransportOrder order in _npcTransportOrders.ToList())
            {
                if (order == null || string.IsNullOrEmpty(order.PartyId))
                    continue;

                MobileParty carrier = MobileParty.All.FirstOrDefault(
                    party => party != null &&
                             party.StringId == order.PartyId);

                // لا نشكر اللاعب إذا لم يكن الناقل ضمن المدافعين أو لم ينجُ.
                if (carrier != null &&
                    carrier.Party != null &&
                    defenders.Contains(carrier.Party))
                {
                    _pendingCarrierBattleThanks.Add(carrier.StringId);
                }
            }
        }

        private static HashSet<PartyBase> GetMapEventSideParties(
            object mapEvent,
            string sideName)
        {
            HashSet<PartyBase> result = new HashSet<PartyBase>();

            object side = ReadRuntimeMember(mapEvent, sideName);
            object partiesObject = ReadRuntimeMember(side, "Parties");

            System.Collections.IEnumerable parties =
                partiesObject as System.Collections.IEnumerable;

            if (parties == null)
                return result;

            foreach (object entry in parties)
            {
                PartyBase party = entry as PartyBase;

                if (party == null)
                {
                    party = ReadRuntimeMember(entry, "Party") as PartyBase;

                    if (party == null)
                    {
                        party = ReadRuntimeMember(entry, "PartyBase")
                            as PartyBase;
                    }
                }

                if (party != null)
                    result.Add(party);
            }

            return result;
        }

        private static object ReadRuntimeMember(
            object instance,
            string memberName)
        {
            if (instance == null)
                return null;

            Type type = instance.GetType();

            try
            {
                PropertyInfo property = AccessTools.Property(type, memberName);

                if (property != null)
                    return property.GetValue(instance, null);
            }
            catch
            {
            }

            try
            {
                FieldInfo field = AccessTools.Field(type, memberName);

                if (field != null)
                    return field.GetValue(instance);
            }
            catch
            {
            }

            return null;
        }

        private void TickPendingCarrierBattleThanks(float dt)
        {
            if (_activeCarrierBattleThanksPartyId != null ||
                _pendingCarrierBattleThanks.Count == 0 ||
                Campaign.Current == null ||
                Hero.MainHero == null ||
                MobileParty.MainParty == null ||
                MobileParty.MainParty.Party == null ||
                PlayerEncounter.Current != null ||
                Hero.OneToOneConversationHero != null ||
                Settlement.CurrentSettlement != null)
            {
                return;
            }

            foreach (string partyId in _pendingCarrierBattleThanks.ToList())
            {
                NpcTransportOrder order = _npcTransportOrders.FirstOrDefault(
                    item => item != null && item.PartyId == partyId);

                MobileParty carrier = MobileParty.All.FirstOrDefault(
                    party => party != null && party.StringId == partyId);

                if (order == null ||
                    carrier == null ||
                    carrier.Party == null)
                {
                    _pendingCarrierBattleThanks.Remove(partyId);
                    continue;
                }

                Hero captain = Hero.FindFirst(
                    hero => hero != null &&
                            hero.StringId == order.CaptainHeroId);

                if (captain == null ||
                    !captain.IsAlive ||
                    captain.PartyBelongedTo != carrier)
                {
                    _pendingCarrierBattleThanks.Remove(partyId);
                    continue;
                }

                _pendingCarrierBattleThanks.Remove(partyId);
                _activeCarrierBattleThanksPartyId = partyId;

                try
                {
                    Campaign.Current.CurrentConversationContext =
                        ConversationContext.Default;

                    CampaignMapConversation.OpenConversation(
                        new ConversationCharacterData(
                            Hero.MainHero.CharacterObject,
                            MobileParty.MainParty.Party),
                        new ConversationCharacterData(
                            captain.CharacterObject,
                            carrier.Party));
                }
                catch
                {
                    _activeCarrierBattleThanksPartyId = null;
                }

                return;
            }
        }

        private bool IsCurrentCarrierBattleThanks()
        {
            Hero speaker = Hero.OneToOneConversationHero;

            MobileParty carrier =
                speaker != null ? speaker.PartyBelongedTo : null;

            return carrier != null &&
                   carrier.StringId == _activeCarrierBattleThanksPartyId;
        }

        private void FinishCarrierBattleThanksDialogue()
        {
            _activeCarrierBattleThanksPartyId = null;
        }
        public override void SyncData(IDataStore dataStore)
        {
            string recordsPayload = string.Empty;

            if (dataStore.IsSaving)
                recordsPayload = SerializeRecords();

            dataStore.SyncData(SaveKey, ref recordsPayload);

            if (dataStore.IsLoading)
            {
                _slaves.Clear();
                _slaves.AddRange(DeserializeRecords(recordsPayload));
                NormalizeLoadedMountedSlaveRecords();
            }

            string cooldownPayload = string.Empty;

            if (dataStore.IsSaving)
                cooldownPayload = SerializeConditionCooldowns();

            dataStore.SyncData(
                ConditionsCooldownSaveKey,
                ref cooldownPayload);

            if (dataStore.IsLoading)
                LoadConditionCooldowns(cooldownPayload);

            dataStore.SyncData(
                PersuasionAttemptsSaveKey,
                ref _attemptedLeaderIds);

            if (_attemptedLeaderIds == null)
                _attemptedLeaderIds = new List<string>();

            string transportPayload = string.Empty;

            if (dataStore.IsSaving)
                transportPayload = SerializeNpcTransportOrders();

            dataStore.SyncData(
                NpcTransportSaveKey,
                ref transportPayload);

            if (dataStore.IsLoading)
            {
                _npcTransportOrders.Clear();
                _npcTransportOrders.AddRange(
                    DeserializeNpcTransportOrders(transportPayload));

                _transportRouteInitialized.Clear();
                _transportThreatOverrides.Clear();
            }

            dataStore.SyncData(
                NpcTransportRefundSaveKey,
                ref _pendingTransportRefund);

            if (_pendingTransportRefund < 0)
                _pendingTransportRefund = 0;

            if (dataStore.IsLoading)
                _allowSlaveFreedomPurchases = false;

            dataStore.SyncData(
                SlaveFreedomPurchasesSaveKey,
                ref _allowSlaveFreedomPurchases);

            string restockPayload = string.Empty;

            if (dataStore.IsSaving)
                restockPayload = SerializeNpcMarketRestockDays();

            dataStore.SyncData(
                NpcMarketRestockSaveKey,
                ref restockPayload);

            if (dataStore.IsLoading)
                LoadNpcMarketRestockDays(restockPayload);
        }
        private string SerializeNpcMarketRestockDays()
        {
            return string.Join(
                "\n",
                _lastNpcMarketRestockDayBySettlement.Select(pair =>
                    Encode(pair.Key) + "|" +
                    pair.Value.ToString(CultureInfo.InvariantCulture)));
        }
        private void TickTransportOrders(float dt)
        {
            ProcessPendingTransportArrivals();
            _transportAiCheckTimer += dt;

            if (_transportAiCheckTimer < TransportAiCheckInterval)
                return;

            _transportAiCheckTimer = 0f;

            foreach (NpcTransportOrder order in _npcTransportOrders.ToList())
            {
                if (order == null)
                    continue;

                MobileParty carrier = MobileParty.All.FirstOrDefault(
                    party => party != null &&
                             party.StringId == order.PartyId);

                if (carrier == null)
                {
                    SlaveCarrierSpeedFloorPatch.Unregister(order.PartyId);
                    _transportThreatOverrides.Remove(order.PartyId);
                    _transportRouteInitialized.Remove(order.PartyId);
                    _pendingCarrierBattleThanks.Remove(order.PartyId);

                    if (_activeCarrierBattleThanksPartyId == order.PartyId)
                        _activeCarrierBattleThanksPartyId = null;

                    using (CarrierTransferNotificationScope.Begin())
                    {
                        RemoveTemporaryCarrierHero(
                            order.CaptainHeroId,
                            order.PartyId);
                    }

                    _npcTransportOrders.Remove(order);
                    continue;
                }

                if (carrier.Ai == null)
                    continue;

                carrier.Ai.EnableAi();

                Settlement target =
                    order.Phase == NpcTransportPhase.Outbound
                        ? Settlement.Find(order.DestinationSettlementId)
                        : Settlement.Find(order.SellerSettlementId);

                if (target == null)
                    continue;

                bool atTarget =
                    carrier.CurrentSettlement != null &&
                    carrier.CurrentSettlement.StringId == target.StringId;

                if (HasNearbyHostileParty(carrier))
                {
                    _transportThreatOverrides.Add(carrier.StringId);
                    carrier.Ai.SetDoNotMakeNewDecisions(false);
                    continue;
                }

                bool threatJustCleared =
                    _transportThreatOverrides.Remove(carrier.StringId);

                bool pendingStateWasStale = false;

                if (order.PendingDeliveryAtDestination && !atTarget)
                {
                    order.PendingDeliveryAtDestination = false;
                    pendingStateWasStale = true;
                }

                if (order.PendingRefundAtSellerArrival && !atTarget)
                {
                    order.PendingRefundAtSellerArrival = false;
                    pendingStateWasStale = true;
                }

                if (atTarget)
                {
                    carrier.Ai.SetDoNotMakeNewDecisions(true);

                    if (order.Phase == NpcTransportPhase.Outbound ||
                        order.Phase == NpcTransportPhase.ReturningAfterTake)
                    {
                        // بعض الإصدارات لا تطلق SettlementEntered لكل ناقل؛
                        // أعد جدولة الوصول من التحديث الدوري كي لا يبقى ساكنًا.
                        QueueTransportArrival(carrier, order);
                    }

                    continue;
                }

                bool routeWasInitialized =
                    _transportRouteInitialized.Contains(carrier.StringId);

                if (threatJustCleared ||
                    pendingStateWasStale ||
                    !routeWasInitialized)
                {
                    SetTransportPartyDestination(carrier, target);
                }
                else
                {
                    carrier.Ai.SetDoNotMakeNewDecisions(true);
                }
            }
        }
        private static bool HasNearbyHostileParty(MobileParty carrier)
        {
            if (carrier == null ||
                carrier.Party == null ||
                carrier.Party.MapFaction == null)
            {
                return false;
            }

            IFaction carrierFaction = carrier.Party.MapFaction;
            float carrierStrength = EstimatePartyStrength(carrier);
            float threatRadiusSquared =
                TransportThreatRadius * TransportThreatRadius;

            foreach (MobileParty other in MobileParty.All)
            {
                if (other == null ||
                    other == carrier ||
                    other.Party == null ||
                    other.Party.MapFaction == null)
                {
                    continue;
                }

                IFaction otherFaction = other.Party.MapFaction;

                if (otherFaction.StringId == carrierFaction.StringId ||
                    !FactionManager.IsAtWarAgainstFaction(
                        carrierFaction,
                        otherFaction))
                {
                    continue;
                }

                if (carrier.Position.DistanceSquared(other.Position) >
                    threatRadiusSquared)
                {
                    continue;
                }

                float otherStrength = EstimatePartyStrength(other);

                if (otherStrength <= 0f)
                    continue;

                if (carrierStrength <= 0f ||
                    otherStrength >=
                        carrierStrength * TransportThreatStrengthRatio)
                {
                    return true;
                }
            }

            return false;
        }
        private void LoadNpcMarketRestockDays(string payload)
        {
            _lastNpcMarketRestockDayBySettlement.Clear();

            if (string.IsNullOrEmpty(payload))
                return;

            string[] lines = payload.Split(
                new[] { '\n' },
                StringSplitOptions.RemoveEmptyEntries);

            foreach (string line in lines)
            {
                string[] fields = line.Split('|');
                int day;

                if (fields.Length != 2 ||
                    !int.TryParse(
                        fields[1],
                        NumberStyles.Integer,
                        CultureInfo.InvariantCulture,
                        out day))
                {
                    continue;
                }

                string settlementId = Decode(fields[0]);

                if (!string.IsNullOrEmpty(settlementId))
                {
                    _lastNpcMarketRestockDayBySettlement[settlementId] =
                        Math.Max(0, day);
                }
            }
        }
        private void OnSessionLaunched(CampaignGameStarter starter)
        {
            starter.AddGameMenu(
                "ssp_yard",
                L("SSP_MENU_YARD", "Slave Yard"),
                args => { });

            starter.AddGameMenu(
                "ssp_yard_workers",
                L("SSP_MENU_WORKERS", "Workforce"),
                args => { });

            starter.AddGameMenu(
                "ssp_yard_market",
                L("SSP_MENU_MARKET", "Yard Trade"),
                args => { });

            AddYardEntry(starter, "town", "town");
            AddYardEntry(starter, "castle", "castle");
            AddYardEntry(starter, "village", "village");

            // في المستوطنة غير المملوكة يظهر التاجر في قائمة المستوطنة.
            // في مستوطنتك يظهر تحت قائمة التجارة داخل الساحة، لتجنب تكرار الخيار.
            AddNpcMarketEntry(starter, "town", "town");
            AddNpcMarketEntry(starter, "castle", "castle");
            AddNpcMarketEntry(starter, "village", "village");
            AddNpcTransportRefundEntry(
    starter, "town_backstreet", "ssp_transport_refund_tavern");

            AddNpcTransportRefundEntry(
                starter, "village", "ssp_transport_refund_village");

            AddNpcTransportRefundEntry(
                starter, "castle", "ssp_transport_refund_castle");
            // القائمة الرئيسية: خمس خيارات واضحة.
            starter.AddGameMenuOption(
                "ssp_yard",
                "ssp_report",
                L("SSP_OPT_REPORT", "View the yard ledger"),
                CanUseYard,
                ShowReport,
                false,
                0);

            starter.AddGameMenuOption(
                "ssp_yard",
                "ssp_open_workers",
                L("SSP_OPT_WORKER_MENU", "Manage workers"),
                CanOpenWorkerManagement,
                OpenWorkerManagement,
                false,
                1);

            starter.AddGameMenuOption(
                "ssp_yard",
                "ssp_open_trade",
                L("SSP_OPT_TRADE_MENU", "Trade in captives"),
                CanOpenYardMarket,
                OpenYardMarket,
                false,
                2);

            starter.AddGameMenuOption(
                "ssp_yard",
                "ssp_improve_conditions",
                "{=SSP_OPT_IMPROVE}Improve conditions ({SSP_CONDITION_COST} denars)",
                CanImproveConditions,
                ImproveConditions,
                false,
                3);

            starter.AddGameMenuOption(
                "ssp_yard",
                "ssp_back",
                L("SSP_OPT_BACK", "Return to settlement"),
                CanGoBack,
                GoBack,
                true,
                -1);

            // قائمة إدارة العمال.
            starter.AddGameMenuOption(
                "ssp_yard_workers",
                "ssp_yard_capacity_info",
                L("SSP_OPT_YARD_CAPACITY", "View slave yard capacity"),
                CanUseYard,
                ShowYardCapacityInfo,
                false,
                0);

            starter.AddGameMenuOption(
                "ssp_yard_workers",
                "ssp_transfer_lords",
                L("SSP_OPT_ENSLAVE_LORDS", "Assign captured lords to the yard"),
                CanTransferLords,
                OpenLordTransfer,
                false,
                1);

            starter.AddGameMenuOption(
                "ssp_yard_workers",
                "ssp_transfer_regulars",
                L("SSP_OPT_ENSLAVE_REGULARS", "Assign regular prisoners to the yard"),
                CanTransferRegulars,
                OpenRegularTransfer,
                false,
                2);

            starter.AddGameMenuOption(
                "ssp_yard_workers",
                "ssp_withdraw_workers",
                L("SSP_OPT_WITHDRAW_WORKERS", "Recruit Slaves"),
                CanWithdrawWorkers,
                OpenWorkerWithdrawal,
                false,
                3);

            starter.AddGameMenuOption(
                "ssp_yard_workers",
                "ssp_withdraw_workers_to_prisoners",
                L("SSP_OPT_WITHDRAW_TO_PRISONERS", "Pick Up Slaves"),
                CanWithdrawWorkers,
                OpenWorkerPrisonerWithdrawal,
                false,
                4);
            starter.AddGameMenuOption(
            "ssp_yard_workers",
            "ssp_transport_yard_slaves",
            L("SSP_OPT_TRANSPORT_YARD_SLAVES",
                "Send slaves to another settlement"),
            CanTransportYardSlaves,
            OpenYardSlaveTransportSelection,
            false,
            4);
            starter.AddGameMenuOption(
                "ssp_yard_workers",
                "ssp_talk_to_leader",
                L("SSP_OPT_TALK_TO_LEADER", "Speak with a captured leader"),
                CanTalkToSlaveLeader,
                OpenSlaveLeaderSelection,
                false,
                6);

            starter.AddGameMenuOption(
                "ssp_yard_workers",
                "ssp_workers_back",
                L("SSP_OPT_BACK_TO_YARD", "Back to the yard"),
                CanGoBack,
                ReturnToYardMenu,
                true,
                -1);

            // قائمة التجارة: خياران فقط.
            starter.AddGameMenuOption(
                "ssp_yard_market",
                "ssp_sell_yard_slaves",
                L("SSP_OPT_SELL_YARD_SLAVES", "Sell Slaves"),
                CanSellYardSlaves,
                OpenYardSlaveSale,
                false,
                0);

            starter.AddGameMenuOption(
                "ssp_yard_market",
                "ssp_local_npc_market",
                L("SSP_OPT_LOCAL_NPC_MARKET", "Visit the local slave trader"),
                CanOpenNpcMarket,
                OpenNpcMarket,
                false,
                1);

            starter.AddGameMenuOption(
                "ssp_yard_market",
                "ssp_market_back",
                L("SSP_OPT_BACK_TO_YARD", "Back to the yard"),
                CanGoBack,
                ReturnToYardMenu,
                true,
                -1);

            RegisterSlaveLeaderDialogues(starter);
            RegisterNpcTransportDialogues(starter);
            RegisterAutonomousTraderDialogues(starter);
            RegisterYardTransferDialogues(starter);
        }
        private void RegisterYardTransferDialogues(
            CampaignGameStarter starter)
        {
            starter.AddDialogLine(
                "ssp_yard_carrier_greeting",
                "start",
                "ssp_yard_carrier_options",
                "{=SSP_YARD_CARRIER_GREETING}Your {SSP_YARD_CARRIER_COUNT} followers are safe, my lord. We are bound for {SSP_YARD_CARRIER_SETTLEMENT}, and the journey has gone well.",
                IsCurrentYardTransferCarrier,
                null,
                DialoguePriority + 2);

            starter.AddPlayerLine(
                "ssp_yard_carrier_take",
                "ssp_yard_carrier_options",
                "close_window",
                "{=SSP_YARD_CARRIER_TAKE}I'll take them.",
                IsCurrentYardTransferCarrier,
                TakeYardTransferCaptives,
                DialoguePriority + 2);

            starter.AddPlayerLine(
                "ssp_yard_carrier_ask_danger",
                "ssp_yard_carrier_options",
                "ssp_yard_carrier_danger_reply",
                "{=SSP_YARD_CARRIER_ASK_DANGER}Did you meet any danger on the road?",
                IsCurrentYardTransferCarrier,
                null,
                DialoguePriority + 2);

            starter.AddDialogLine(
                "ssp_yard_carrier_danger_reply",
                "ssp_yard_carrier_danger_reply",
                "ssp_yard_carrier_options",
                "{=SSP_YARD_CARRIER_DANGER_REPLY}A few outlaws came near, but our guards drove them off. Your followers are safe.",
                IsCurrentYardTransferCarrier,
                null,
                DialoguePriority + 2);

            starter.AddPlayerLine(
                "ssp_yard_carrier_ask_supplies",
                "ssp_yard_carrier_options",
                "ssp_yard_carrier_supplies_reply",
                "{=SSP_YARD_CARRIER_ASK_SUPPLIES}How are they faring? Do you have enough supplies?",
                IsCurrentYardTransferCarrier,
                null,
                DialoguePriority + 2);

            starter.AddDialogLine(
                "ssp_yard_carrier_supplies_reply",
                "ssp_yard_carrier_supplies_reply",
                "ssp_yard_carrier_options",
                "{=SSP_YARD_CARRIER_SUPPLIES_REPLY}We have enough provisions. They are weary from the road, but all are well.",
                IsCurrentYardTransferCarrier,
                null,
                DialoguePriority + 2);

            starter.AddPlayerLine(
                "ssp_yard_carrier_continue",
                "ssp_yard_carrier_options",
                "ssp_yard_carrier_continue_reply",
                "{=SSP_YARD_CARRIER_CONTINUE}Good work. Continue to {SSP_YARD_CARRIER_SETTLEMENT}; see that they arrive safely.",
                IsCurrentYardTransferCarrier,
                null,
                DialoguePriority + 2);

            starter.AddDialogLine(
                "ssp_yard_carrier_continue_reply",
                "ssp_yard_carrier_continue_reply",
                "close_window",
                "{=SSP_YARD_CARRIER_CONTINUE_REPLY}As you command, my lord. We will make for the settlement and await your orders.",
                IsCurrentYardTransferCarrier,
                EndNpcTransportConversation,
                DialoguePriority + 2);
        }
        private NpcTransportOrder GetCurrentYardTransferOrder()
        {
            NpcTransportOrder order = GetCurrentNpcTransportOrder();

            Hero speaker = Hero.OneToOneConversationHero;
            MobileParty carrier =
                speaker != null ? speaker.PartyBelongedTo : null;

            if (order == null ||
                carrier == null ||
                !order.IsYardTransfer ||
                order.Phase != NpcTransportPhase.Outbound)
            {
                return null;
            }

            Settlement destination =
                Settlement.Find(order.DestinationSettlementId);

            // أسماء خاصة بهذا الحوار لتجنب تعارض COUNT العام مع الحوارات الأخرى.
            MBTextManager.SetTextVariable(
                "SSP_YARD_CARRIER_COUNT",
                carrier.PrisonRoster.TotalManCount,
                false);

            TextObject destinationText = destination != null
                ? destination.Name
                : T("SSP_MARKET_GENERIC", "the market");

            MBTextManager.SetTextVariable(
                "SSP_YARD_CARRIER_SETTLEMENT",
                destinationText,
                false);

            return order;
        }
        private bool IsCurrentYardTransferCarrier()
        {
            return GetCurrentYardTransferOrder() != null;
        }

        private void TakeYardTransferCaptives()
        {
            NpcTransportOrder order = GetCurrentYardTransferOrder();
            Hero speaker = Hero.OneToOneConversationHero;
            MobileParty carrier =
                speaker != null ? speaker.PartyBelongedTo : null;

            if (order == null ||
                carrier == null ||
                MobileParty.MainParty == null ||
                MobileParty.MainParty.Party == null)
            {
                EndNpcTransportConversation();
                return;
            }

            TroopRoster beforeCargo =
                carrier.PrisonRoster.CloneRosterData();

            MoveAllNpcPrisoners(
                carrier.PrisonRoster,
                MobileParty.MainParty.Party);

            RemoveYardRecordsForMovedCargo(
                order,
                beforeCargo,
                carrier.PrisonRoster);

            order.TotalCaptives =
                carrier.PrisonRoster.TotalManCount;

            if (carrier.PrisonRoster.TotalManCount == 0)
            {
                Settlement seller =
                    Settlement.Find(order.SellerSettlementId);

                if (seller != null)
                {
                    order.Phase =
                        NpcTransportPhase.ReturningAfterTake;

                    SetTransportPartyDestination(carrier, seller);
                }
            }

            EndNpcTransportConversation();
        }
        private void RemoveYardRecordsForMovedCargo(
            NpcTransportOrder order,
            TroopRoster beforeCargo,
            TroopRoster remainingCargo)
        {
            if (order == null ||
                beforeCargo == null ||
                remainingCargo == null)
            {
                return;
            }

            string marker =
                GetYardTransitMarker(order.PartyId);

            foreach (TroopRosterElement element
                     in beforeCargo.GetTroopRoster())
            {
                if (element.Character == null)
                    continue;

                int moved = element.Number -
                    remainingCargo.GetTroopCount(element.Character);

                if (moved <= 0)
                    continue;

                List<SlaveRecord> records = _slaves
                    .Where(record =>
                        record != null &&
                        record.SettlementId == marker &&
                        record.SourceTroopId ==
                            element.Character.StringId)
                    .Take(moved)
                    .ToList();

                foreach (SlaveRecord record in records)
                    _slaves.Remove(record);
            }
        }
        private bool CanTransportYardSlaves(MenuCallbackArgs args)
        {
            args.optionLeaveType = GameMenuOption.LeaveType.Manage;

            Settlement source = GetCurrentOwnedSettlement();

            return source != null &&
                   GetWorkers(source.StringId).Any(record =>
                       record != null &&
                       CharacterObject.Find(record.SourceTroopId) != null);
        }

        private void OpenYardSlaveTransportSelection(MenuCallbackArgs args)
        {
            Settlement source = GetCurrentOwnedSettlement();

            if (source == null)
                return;

            TroopRoster available =
                TroopRoster.CreateDummyTroopRoster();

            foreach (SlaveRecord record in GetWorkers(source.StringId))
            {
                if (record == null)
                    continue;

                CharacterObject character =
                    CharacterObject.Find(record.SourceTroopId);

                if (character != null)
                    available.AddToCounts(character, 1);
            }

            if (available.TotalManCount <= 0)
                return;

            OpenTransferScreen(
                source,
                available,
                TroopRoster.CreateDummyTroopRoster(),
                TransferMode.TransportYardSlaves,
                false,
                L("SSP_YARD_TRANSPORT_LEFT", "Slaves in this yard"),
                L("SSP_YARD_TRANSPORT_RIGHT", "Selected for transport"));
        }
        private void RegisterAutonomousTraderDialogues(
    CampaignGameStarter starter)
        {
            starter.AddDialogLine(
                "ssp_autonomous_trader_greeting",
                "start",
                "ssp_autonomous_trader_options",
                "{=SSP_AUTONOMOUS_TRADER_GREETING}Our caravan bears {COUNT} slaves to {SETTLEMENT}. Have you business?",
                IsCurrentAutonomousTrader,
                null,
                DialoguePriority + 2);

            starter.AddPlayerLine(
                "ssp_autonomous_trader_buy",
                "ssp_autonomous_trader_options",
                "close_window",
                "{=SSP_AUTONOMOUS_TRADER_BUY}I will buy slaves from your cargo.",
                CanBuyFromAutonomousTrader,
                OpenAutonomousTraderPurchase,
                DialoguePriority + 2);

            starter.AddPlayerLine(
                "ssp_autonomous_trader_demand",
                "ssp_autonomous_trader_options",
                "ssp_autonomous_trader_demanded",
                "{=SSP_AUTONOMOUS_TRADER_DEMAND}Hand over your slaves, or your realm shall answer for it.",
                CanDemandAutonomousTrader,
                null,
                DialoguePriority + 2);

            // هذا هو الإنذار؛ لا تُعلن الحرب من هذا السطر.
            starter.AddDialogLine(
                "ssp_autonomous_trader_refusal",
                "ssp_autonomous_trader_demanded",
                "ssp_autonomous_trader_confirm_war",
                "{=SSP_AUTONOMOUS_TRADER_REFUSAL}We bow to no threat. If you press this claim, you declare war.",
                CanConfirmAutonomousTraderWar,
                null,
                DialoguePriority + 2);

            // إعلان الحرب يحصل فقط إذا اختار اللاعب هذا التأكيد الثاني.
            starter.AddPlayerLine(
                "ssp_autonomous_trader_confirm_war",
                "ssp_autonomous_trader_confirm_war",
                "close_window",
                "{=SSP_AUTONOMOUS_TRADER_CONFIRM_WAR}I understand. I declare war on your realm.",
                CanConfirmAutonomousTraderWar,
                ConfirmAutonomousTraderWar,
                DialoguePriority + 2);

            starter.AddPlayerLine(
                "ssp_autonomous_trader_withdraw",
                "ssp_autonomous_trader_confirm_war",
                "ssp_autonomous_trader_options",
                "{=SSP_AUTONOMOUS_TRADER_WITHDRAW}I withdraw my threat. Leave in peace.",
                CanConfirmAutonomousTraderWar,
                null,
                DialoguePriority + 2);

            starter.AddPlayerLine(
                "ssp_autonomous_trader_leave",
                "ssp_autonomous_trader_options",
                "close_window",
                "{=SSP_AUTONOMOUS_TRADER_LEAVE}Ride on. We have no quarrel.",
                IsCurrentAutonomousTrader,
                EndNpcTransportConversation,
                DialoguePriority + 2);
        }

        private bool TryGetCurrentAutonomousTrader(
            out NpcTransportOrder order,
            out MobileParty trader)
        {
            order = null;
            trader = null;

            Hero speaker = Hero.OneToOneConversationHero;
            if (speaker == null || speaker.PartyBelongedTo == null)
                return false;

            trader = speaker.PartyBelongedTo;
            order = FindNpcTransportOrder(trader);

            if (order == null ||
                !order.IsAutonomousTrader ||
                order.Phase != NpcTransportPhase.Outbound)
            {
                order = null;
                trader = null;
                return false;
            }

            Settlement destination =
                Settlement.Find(order.DestinationSettlementId);

            MBTextManager.SetTextVariable(
                "COUNT",
                trader.PrisonRoster.TotalManCount,
                false);

            if (destination != null)
            {
                MBTextManager.SetTextVariable(
                    "SETTLEMENT",
                    destination.Name,
                    false);
            }
            else
            {
                MBTextManager.SetTextVariable(
                    "SETTLEMENT",
                    T("SSP_MARKET_GENERIC", "the market"),
                    false);
            }

            return true;
        }
        private static IFaction GetPlayerWarFaction()
        {
            if (Clan.PlayerClan == null)
                return null;

            if (Clan.PlayerClan.Kingdom != null)
                return Clan.PlayerClan.Kingdom;

            return Clan.PlayerClan;
        }

        private static bool ArePlayerAndTraderAtWar(MobileParty trader)
        {
            IFaction playerFaction = GetPlayerWarFaction();
            IFaction traderFaction =
                trader != null && trader.Party != null
                    ? trader.Party.MapFaction
                    : null;

            if (playerFaction == null ||
                traderFaction == null ||
                playerFaction.StringId == traderFaction.StringId)
            {
                return false;
            }

            return FactionManager.IsAtWarAgainstFaction(
                playerFaction,
                traderFaction);
        }

        private bool IsCurrentAutonomousTrader()
        {
            NpcTransportOrder order;
            MobileParty trader;

            return TryGetCurrentAutonomousTrader(out order, out trader) &&
                   !ArePlayerAndTraderAtWar(trader);
        }

        private bool CanBuyFromAutonomousTrader()
        {
            NpcTransportOrder order;
            MobileParty trader;

            if (!TryGetCurrentAutonomousTrader(
                    out order,
                    out trader) ||
                order == null ||
                trader == null ||
                trader.PrisonRoster == null ||
                ArePlayerAndTraderAtWar(trader))
            {
                return false;
            }

            Settlement seller =
                Settlement.Find(order.SellerSettlementId);

            CultureObject culture =
                seller != null ? seller.Culture : null;

            if (culture == null)
                return false;

            return trader.PrisonRoster
                .GetTroopRoster()
                .Any(element =>
                    element.Character != null &&
                    element.Number > 0 &&
                    IsNpcMarketRestockCandidate(
                        element.Character,
                        culture));
        }
        private bool CanDemandAutonomousTrader()
        {
            NpcTransportOrder order;
            MobileParty trader;

            if (!TryGetCurrentAutonomousTrader(out order, out trader) ||
                ArePlayerAndTraderAtWar(trader))
            {
                return false;
            }

            IFaction playerFaction = GetPlayerWarFaction();
            IFaction traderFaction =
                trader.Party != null ? trader.Party.MapFaction : null;

            return playerFaction != null &&
                   traderFaction != null &&
                   playerFaction.StringId != traderFaction.StringId;
        }

        private bool CanConfirmAutonomousTraderWar()
        {
            return CanDemandAutonomousTrader();
        }

        private void ConfirmAutonomousTraderWar()
        {
            NpcTransportOrder order;
            MobileParty trader;

            if (!TryGetCurrentAutonomousTrader(out order, out trader) ||
                !CanDemandAutonomousTrader())
            {
                EndNpcTransportConversation();
                return;
            }

            IFaction playerFaction = GetPlayerWarFaction();
            IFaction traderFaction =
                trader.Party != null ? trader.Party.MapFaction : null;

            if (playerFaction != null &&
                traderFaction != null &&
                playerFaction.StringId != traderFaction.StringId &&
                !FactionManager.IsAtWarAgainstFaction(
                    playerFaction,
                    traderFaction))
            {
                DeclareWarAction.ApplyByPlayerHostility(
                    playerFaction,
                    traderFaction);
            }

            EndNpcTransportConversation();
        }
        private static bool TryRemoveNormalFootTroops(
            TroopRoster source,
            Dictionary<CharacterObject, int> picks)
        {
            if (source == null ||
                picks == null ||
                picks.Count == 0)
            {
                return false;
            }

            foreach (KeyValuePair<CharacterObject, int> entry in picks)
            {
                if (!IsNpcMarketRestockCandidate(entry.Key) ||
                    entry.Value <= 0 ||
                    source.GetTroopCount(entry.Key) < entry.Value)
                {
                    return false;
                }
            }

            List<KeyValuePair<CharacterObject, int>> removed =
                new List<KeyValuePair<CharacterObject, int>>();

            foreach (KeyValuePair<CharacterObject, int> entry in picks)
            {
                int removedNow = RemoveFromRoster(
                    source,
                    entry.Key,
                    entry.Value);

                if (removedNow != entry.Value)
                {
                    if (removedNow > 0)
                    {
                        source.AddToCounts(
                            entry.Key,
                            removedNow);
                    }

                    foreach (KeyValuePair<CharacterObject, int> previous
                             in removed)
                    {
                        source.AddToCounts(
                            previous.Key,
                            previous.Value);
                    }

                    return false;
                }

                removed.Add(entry);
            }

            return true;
        }
        private void OpenAutonomousTraderPurchase()
        {
            NpcTransportOrder order;
            MobileParty trader;

            if (!TryGetCurrentAutonomousTrader(
                    out order,
                    out trader) ||
                order == null ||
                trader == null ||
                trader.PrisonRoster == null ||
                MobileParty.MainParty == null)
            {
                return;
            }

            Settlement seller =
                Settlement.Find(order.SellerSettlementId);

            CultureObject culture =
                seller != null ? seller.Culture : null;

            if (culture == null)
                return;

            TroopRoster stock =
                TroopRoster.CreateDummyTroopRoster();

            foreach (TroopRosterElement element
                     in trader.PrisonRoster.GetTroopRoster())
            {
                if (element.Character == null ||
                    element.Number <= 0 ||
                    !IsNpcMarketRestockCandidate(
                        element.Character,
                        culture))
                {
                    continue;
                }

                stock.AddToCounts(
                    element.Character,
                    element.Number);
            }

            if (stock.TotalManCount <= 0)
                return;

            string traderPartyId = trader.StringId;

            EndNpcTransportConversation();

            OpenTransferScreen(
                null,
                stock,
                TroopRoster.CreateDummyTroopRoster(),
                TransferMode.BuyNpcTraderCaptives,
                false,
                L(
                    "SSP_AUTONOMOUS_TRADER_LEFT",
                    "Slaves aboard the caravan"),
                L(
                    "SSP_AUTONOMOUS_TRADER_RIGHT",
                    "Selected for purchase"),
                traderPartyId);
        }
        private bool CanSellYardSlaves(MenuCallbackArgs args)
        {
            args.optionLeaveType = GameMenuOption.LeaveType.Trade;

            Settlement settlement = GetCurrentOwnedSettlement();

            return settlement != null &&
                   settlement.Party != null &&
                   GetWorkers(settlement.StringId).Any(IsSellableYardRecord);
        }

        private void OpenYardSlaveSale(MenuCallbackArgs args)
        {
            Settlement settlement = GetCurrentOwnedSettlement();

            if (settlement == null || settlement.Party == null)
                return;

            TroopRoster available =
                TroopRoster.CreateDummyTroopRoster();

            foreach (SlaveRecord record in GetWorkers(settlement.StringId))
            {
                if (!IsSellableYardRecord(record))
                    continue;

                CharacterObject character =
                    CharacterObject.Find(record.SourceTroopId);

                if (character != null)
                    available.AddToCounts(character, 1);
            }

            if (available.TotalManCount <= 0)
                return;

            OpenTransferScreen(
                settlement,
                available,
                TroopRoster.CreateDummyTroopRoster(),
                TransferMode.SellYardSlaves,
                false,
                L("SSP_SELL_LEFT", "Workers in this yard"),
                L("SSP_SELL_RIGHT", "Selected to sell"));
        }
        private void AddYardEntry(
            CampaignGameStarter starter,
            string sourceMenuId,
            string suffix)
        {
            starter.AddGameMenuOption(
                sourceMenuId,
                "ssp_open_yard_" + suffix,
                L("SSP_OPT_MANAGE_YARD", "Manage slave yard"),
                CanOpenYard,
                args => OpenYardFrom(sourceMenuId),
                false,
                -1);
        }
        private void OpenWorkerPrisonerWithdrawal(MenuCallbackArgs args)
        {
            Settlement settlement = GetCurrentOwnedSettlement();

            if (settlement == null || MobileParty.MainParty == null)
                return;

            TroopRoster available = TroopRoster.CreateDummyTroopRoster();

            foreach (SlaveRecord record in GetWorkers(settlement.StringId))
            {
                if (!IsRegularWorkerRecord(record))
                    continue;

                CharacterObject character =
                    CharacterObject.Find(record.SourceTroopId);

                if (character != null)
                    available.AddToCounts(character, 1);
            }

            if (available.TotalManCount <= 0)
                return;

            OpenTransferScreen(
                settlement,
                available,
                TroopRoster.CreateDummyTroopRoster(),
                TransferMode.WithdrawWorkersToPrisoners,
                false,
                L("SSP_WITHDRAW_LEFT", "Workers in this yard"),
                L("SSP_WITHDRAW_TO_PRISONERS_RIGHT",
                    "Selected to join your prisoners"));
        }
        private bool CanOpenWorkerManagement(MenuCallbackArgs args)
        {
            args.optionLeaveType = GameMenuOption.LeaveType.Manage;
            return GetCurrentOwnedSettlement() != null;
        }

        private void OpenWorkerManagement(MenuCallbackArgs args)
        {
            if (GetCurrentOwnedSettlement() != null)
                GameMenu.SwitchToMenu("ssp_yard_workers");
        }

        private bool CanOpenYardMarket(MenuCallbackArgs args)
        {
            args.optionLeaveType = GameMenuOption.LeaveType.Trade;
            return GetCurrentOwnedSettlement() != null;
        }

        private void OpenYardMarket(MenuCallbackArgs args)
        {
            if (GetCurrentOwnedSettlement() != null)
                GameMenu.SwitchToMenu("ssp_yard_market");
        }

        private void ReturnToYardMenu(MenuCallbackArgs args)
        {
            if (GetCurrentOwnedSettlement() != null)
                GameMenu.SwitchToMenu("ssp_yard");
            else
                GoBack(args);
        }

        private void AddNpcMarketEntry(
            CampaignGameStarter starter,
            string sourceMenuId,
            string suffix)
        {
            starter.AddGameMenuOption(
                sourceMenuId,
                "ssp_npc_slave_market_" + suffix,
                L("SSP_NPC_MARKET_OPTION", "Visit the local slave trader"),
                CanOpenNpcMarketFromSettlement,
                OpenNpcMarket,
                false,
                -1);
        }

        private bool CanOpenNpcMarketFromSettlement(MenuCallbackArgs args)
        {
            return CanOpenNpcMarket(args);
        }

        private bool CanOpenNpcMarket(MenuCallbackArgs args)
        {
            args.optionLeaveType = GameMenuOption.LeaveType.Trade;

            return Hero.MainHero != null &&
                   Clan.PlayerClan != null &&
                   IsMarketSettlement(Settlement.CurrentSettlement);
        }

        private static bool IsMarketSettlement(Settlement settlement)
        {
            return settlement != null &&
                   (settlement.IsTown ||
                    settlement.IsCastle ||
                    settlement.IsVillage);
        }

        private void OpenNpcMarket(MenuCallbackArgs args)
        {
            Settlement seller = Settlement.CurrentSettlement;

            if (!IsMarketSettlement(seller))
                return;

            InformationManager.ShowInquiry(
                new InquiryData(
                    L("SSP_NPC_MARKET_TITLE", "Local Slave Market"),
                    L(
                        "SSP_NPC_MARKET_ACTION_TEXT",
                        "Choose whether to buy captives or sell prisoners to the local market."),
                    true,
                    true,
                    L("SSP_NPC_MARKET_BUY", "Buy captives"),
                    L("SSP_NPC_MARKET_SELL", "Sell prisoners"),
                    () => OpenNpcCaptivePurchase(seller),
                    () => OpenNpcPrisonerSale(seller)),
                true);
        }

        private void OpenNpcPrisonerSale(Settlement seller)
        {
            // البيع يفتح قائمة الأسرى مباشرةً، من دون خيار بيع جنود الحزب.
            OpenNpcCaptiveRosterSale(seller);
        }
        private void OpenNpcCaptivePurchase(Settlement seller)
        {
            if (!IsMarketSettlement(seller))
                return;

            TroopRoster stock = BuildNpcMarketPreview(seller);

            if (stock.TotalManCount <= 0)
            {
                Notify(T(
                    "SSP_NPC_MARKET_EMPTY",
                    "There are no NPC captives available here."));
                return;
            }

            OpenTransferScreen(
                seller,
                stock,
                TroopRoster.CreateDummyTroopRoster(),
                TransferMode.BuyNpcCaptives,
                false,
                L("SSP_NPC_MARKET_LEFT", "Local NPC captives"),
                L("SSP_NPC_MARKET_RIGHT", "Selected for purchase"));
        }



        private void OpenNpcCaptiveRosterSale(Settlement seller)
        {
            if (!IsMarketSettlement(seller) ||
                seller.Party == null ||
                Clan.PlayerClan == null ||
                Hero.MainHero == null ||
                MobileParty.MainParty == null ||
                MobileParty.MainParty.PrisonRoster == null)
            {
                return;
            }

            CharacterObject marketSlave =
                GetMarketSlaveTroop(seller.Culture);

            TroopRoster available =
                TroopRoster.CreateDummyTroopRoster();

            foreach (TroopRosterElement element
                     in MobileParty.MainParty.PrisonRoster.GetTroopRoster())
            {
                CharacterObject character = element.Character;

                if (character == null || element.Number <= 0)
                    continue;

                // أبقِ بيع الأبطال الأسير كما كان؛ لا تحوّلهم إلى جندي عادي.
                if (character.IsHero)
                {
                    if (character.HeroObject == null)
                        continue;
                }
                else
                {
                    // لا نعرض الجنود العاديين إذا لم توجد وحدة عبد لثقافة السوق.
                    if (marketSlave == null ||
                        !IsEligiblePlayerSoldier(character))
                    {
                        continue;
                    }
                }

                available.AddToCounts(character, element.Number);
            }

            if (available.TotalManCount <= 0)
            {
                Notify(
                    marketSlave == null
                        ? T(
                            "SSP_SLAVE_CULTURE_TROOP_MISSING",
                            "The slave unit for this settlement's culture is not registered.")
                        : T(
                            "SSP_NPC_SELL_NO_ELIGIBLE_PRISONERS_V2",
                            "You have no eligible prisoners to sell."));
                return;
            }

            OpenTransferScreen(
                seller,
                available,
                TroopRoster.CreateDummyTroopRoster(),
                TransferMode.SellNpcPrisoners,
                false,
                L("SSP_NPC_SELL_LEFT", "Your prisoners"),
                L("SSP_NPC_SELL_RIGHT", "Selected to sell"));
        }

        private void OpenNpcPartyTroopSale(Settlement seller)
        {
            if (!IsMarketSettlement(seller) ||
                seller.Party == null ||
                seller.Culture == null ||
                Clan.PlayerClan == null ||
                Hero.MainHero == null ||
                MobileParty.MainParty == null ||
                MobileParty.MainParty.MemberRoster == null)
            {
                return;
            }

            CharacterObject marketSlave =
                GetMarketSlaveTroop(seller.Culture);

            if (marketSlave == null)
            {
                Notify(T(
                    "SSP_SLAVE_CULTURE_TROOP_MISSING",
                    "The slave unit for this settlement's culture is not registered."));
                return;
            }

            TroopRoster available =
                TroopRoster.CreateDummyTroopRoster();

            foreach (TroopRosterElement element
                     in MobileParty.MainParty.MemberRoster.GetTroopRoster())
            {
                if (element.Character == null ||
                    element.Number <= 0 ||
                    !IsEligiblePlayerSoldier(element.Character))
                {
                    continue;
                }

                available.AddToCounts(
                    element.Character,
                    element.Number);
            }

            if (available.TotalManCount <= 0)
            {
                Notify(T(
                    "SSP_NPC_SELL_NO_ELIGIBLE_TROOPS",
                    "You have no regular troops to sell."));
                return;
            }

            OpenTransferScreen(
                seller,
                available,
                TroopRoster.CreateDummyTroopRoster(),
                TransferMode.SellNpcPrisoners,
                false,
                L("SSP_NPC_TROOPS_SELL_LEFT", "Troops in your party"),
                L("SSP_NPC_TROOPS_SELL_RIGHT", "Selected to sell"),
                null,
                true);
        }

        private void OpenYardFrom(string sourceMenuId)
        {
            if (GetCurrentOwnedSettlement() == null)
                return;

            _returnMenuId = sourceMenuId;
            GameMenu.SwitchToMenu("ssp_yard");
        }

        private bool CanOpenYard(MenuCallbackArgs args)
        {
            args.optionLeaveType = GameMenuOption.LeaveType.Manage;
            return GetCurrentOwnedSettlement() != null;
        }

        private bool CanUseYard(MenuCallbackArgs args)
        {
            args.optionLeaveType = GameMenuOption.LeaveType.Manage;
            return GetCurrentOwnedSettlement() != null;
        }

        private bool CanTransferLords(MenuCallbackArgs args)
        {
            args.optionLeaveType = GameMenuOption.LeaveType.Manage;

            Settlement settlement = GetCurrentOwnedSettlement();

            return settlement != null &&
                   HasAvailablePrisoners(settlement, true);
        }

        private bool CanTransferRegulars(MenuCallbackArgs args)
        {
            args.optionLeaveType = GameMenuOption.LeaveType.Manage;

            Settlement settlement = GetCurrentOwnedSettlement();

            return settlement != null &&
                   HasAvailablePrisoners(settlement, false);
        }

        private bool CanWithdrawWorkers(MenuCallbackArgs args)
        {
            args.optionLeaveType = GameMenuOption.LeaveType.Manage;

            Settlement settlement = GetCurrentOwnedSettlement();

            return settlement != null &&
                   MobileParty.MainParty != null &&
                   GetWorkers(settlement.StringId)
                       .Any(IsRegularWorkerRecord);
        }

        private bool CanTalkToSlaveLeader(MenuCallbackArgs args)
        {
            args.optionLeaveType = GameMenuOption.LeaveType.Conversation;

            Settlement settlement = GetCurrentOwnedSettlement();

            return settlement != null &&
                   GetWorkers(settlement.StringId)
                       .Any(IsPersuadableLeaderRecord);
        }

        private bool CanImproveConditions(MenuCallbackArgs args)
        {
            args.optionLeaveType = GameMenuOption.LeaveType.Trade;

            Settlement settlement = GetCurrentOwnedSettlement();
            if (settlement == null || Hero.MainHero == null)
                return false;

            List<SlaveRecord> workers =
                GetWorkers(settlement.StringId);

            if (workers.Count == 0)
                return false;

            int today = GetCurrentCampaignDay();
            int lastDay;

            if (_lastConditionsDayBySettlement.TryGetValue(
                    settlement.StringId,
                    out lastDay) &&
                today - lastDay < ConditionsCooldownDays)
            {
                return false;
            }

            int cost = GetConditionsCost(workers.Count);

            MBTextManager.SetTextVariable(
                "SSP_CONDITION_COST",
                cost,
                false);

            return Hero.MainHero.Gold >= cost;
        }

        private bool CanGoBack(MenuCallbackArgs args)
        {
            args.optionLeaveType = GameMenuOption.LeaveType.Leave;
            return true;
        }

        private void OpenLordTransfer(MenuCallbackArgs args)
        {
            OpenPrisonerTransfer(true);
        }

        private void OpenRegularTransfer(MenuCallbackArgs args)
        {
            OpenPrisonerTransfer(false);
        }

        private void OpenPrisonerTransfer(bool heroesOnly)
        {
            Settlement settlement = GetCurrentOwnedSettlement();

            if (settlement == null)
                return;

            int capacityRemaining = GetYardCapacityRemaining(settlement);
            if (capacityRemaining <= 0)
            {
                NotifyYardCapacity(settlement, 0);
                return;
            }

            TroopRoster prisoners =
                BuildAvailablePrisonerRoster(settlement, heroesOnly);

            if (prisoners == null || prisoners.TotalManCount <= 0)
            {
                Notify(T(
                    "SSP_NO_MATCHING_PRISONERS",
                    "There are no matching prisoners to transfer."));
                return;
            }

            // لا تمرّر الأبطال إلى PartyScreen كأفراد في roster وهمي.
            if (heroesOnly)
            {
                OpenCapturedLordSelection(settlement, prisoners);
                return;
            }

            TroopRoster currentSlaves =
                BuildSlavePreview(settlement.StringId);

            TextObject rightTitle = T(
                "SSP_RIGHT_ASSIGNED",
                "Slaves assigned to {SETTLEMENT}");
            rightTitle.SetTextVariable("SETTLEMENT", settlement.Name);

            OpenTransferScreen(
                settlement,
                prisoners,
                currentSlaves,
                TransferMode.EnslaveRegulars,
                false,
                L(
                    "SSP_LEFT_REGULARS",
                    "Regular prisoners: party and dungeon"),
                rightTitle.ToString());
        }
        private void OpenCapturedLordSelection(
    Settlement settlement,
    TroopRoster available)
        {
            if (settlement == null ||
                available == null ||
                Clan.PlayerClan == null ||
                settlement.OwnerClan != Clan.PlayerClan)
            {
                return;
            }

            List<CharacterObject> candidates = available
                .GetTroopRoster()
                .Where(element =>
                    element.Character != null &&
                    element.Number > 0 &&
                    element.Character.IsHero &&
                    !string.IsNullOrEmpty(element.Character.StringId))
                .Select(element => element.Character)
                .Where(character =>
                {
                    Hero hero = character.HeroObject;

                    return hero != null &&
                           hero.IsAlive &&
                           hero.IsPrisoner &&
                           IsHeroHeldByPlayer(hero);
                })
                .GroupBy(
                    character => character.StringId,
                    StringComparer.Ordinal)
                .Select(group => group.First())
                .ToList();

            if (candidates.Count == 0)
            {
                Notify(T(
                    "SSP_NO_MATCHING_PRISONERS",
                    "There are no matching prisoners to transfer."));
                return;
            }

            List<InquiryElement> elements = candidates
                .Select(character =>
                {
                    Hero hero = character.HeroObject;
                    CharacterImageIdentifier portrait =
                        hero != null && hero.CharacterObject != null
                            ? new CharacterImageIdentifier(
                                CharacterCode.CreateFrom(hero.CharacterObject))
                            : null;

                    return new InquiryElement(
                        character,
                        hero != null
                            ? hero.Name.ToString()
                            : character.Name.ToString(),
                        portrait,
                        true,
                        string.Empty);
                })
                .ToList();

            int maxSelectable = Math.Min(
                elements.Count,
                GetYardCapacityRemaining(settlement));
            if (maxSelectable <= 0)
            {
                NotifyYardCapacity(settlement, 0);
                return;
            }

            MBInformationManager.ShowMultiSelectionInquiry(
                new MultiSelectionInquiryData(
                    L(
                        "SSP_LORD_TRANSFER_SELECT_TITLE",
                        "Assign captured lords"),
                    L(
                        "SSP_LORD_TRANSFER_SELECT_TEXT",
                        "Select captured lords currently held by you."),
                    elements,
                    true,
                    1,
                    maxSelectable,
                    L("SSP_SELECT", "Select"),
                    L("SSP_CANCEL", "Cancel"),
                    selectedElements =>
                    {
                        if (selectedElements != null &&
                            selectedElements.Count > 0 &&
                            Clan.PlayerClan != null &&
                            settlement.OwnerClan == Clan.PlayerClan)
                        {
                            Dictionary<CharacterObject, int> selected =
                                new Dictionary<CharacterObject, int>();

                            foreach (InquiryElement element in selectedElements)
                            {
                                CharacterObject character =
                                    element.Identifier as CharacterObject;

                                if (character == null || !character.IsHero)
                                    continue;

                                Hero hero = character.HeroObject;

                                if (hero == null ||
                                    !hero.IsAlive ||
                                    !hero.IsPrisoner ||
                                    !IsHeroHeldByPlayer(hero))
                                {
                                    continue;
                                }

                                selected[character] = 1;
                            }

                            if (selected.Count > 0)
                                EnslaveSelectedPrisoners(settlement, selected);
                        }

                        // Re-enter the workers menu immediately so menu options
                        // reflect any prisoner/yard changes after the inquiry closes.
                        if (GetCurrentOwnedSettlement() != null)
                            GameMenu.SwitchToMenu("ssp_yard_workers");
                    },
                    selectedElements =>
                    {
                        // Refresh after dismissing the inquiry without a selection too.
                        if (GetCurrentOwnedSettlement() != null)
                            GameMenu.SwitchToMenu("ssp_yard_workers");
                    },
                    string.Empty),
                true);
        }
        private void OpenWorkerWithdrawal(MenuCallbackArgs args)
        {
            Settlement settlement = GetCurrentOwnedSettlement();

            if (settlement == null || MobileParty.MainParty == null)
                return;

            TroopRoster available =
                TroopRoster.CreateDummyTroopRoster();

            foreach (SlaveRecord record in GetWorkers(settlement.StringId))
            {
                if (!IsRegularWorkerRecord(record))
                    continue;

                CharacterObject character =
                    CharacterObject.Find(record.SourceTroopId);

                if (character != null)
                    available.AddToCounts(character, 1);
            }

            if (available.TotalManCount <= 0)
                return;

            OpenTransferScreen(
                settlement,
                available,
                TroopRoster.CreateDummyTroopRoster(),
                TransferMode.WithdrawWorkers,
                false,
                L("SSP_WITHDRAW_LEFT", "Workers in this yard"),
                L("SSP_WITHDRAW_RIGHT", "Selected to join your troops"));
        }

        private void OpenSlaveLeaderSelection(MenuCallbackArgs args)
        {
            Settlement settlement = GetCurrentOwnedSettlement();

            if (settlement == null)
                return;

            List<SlaveRecord> leaders = GetWorkers(settlement.StringId)
                .Where(IsPersuadableLeaderRecord)
                .ToList();

            if (leaders.Count == 0)
                return;

            List<InquiryElement> elements = leaders
                .Select(record =>
                {
                    Hero leader = Hero.FindFirst(
                        h => h != null && h.StringId == record.HeroId);

                    string title = !string.IsNullOrEmpty(record.DisplayName)
                        ? record.DisplayName
                        : leader != null
                            ? leader.Name.ToString()
                            : record.HeroId;

                    CharacterImageIdentifier portrait =
                        leader != null && leader.CharacterObject != null
                            ? new CharacterImageIdentifier(
                                CharacterCode.CreateFrom(leader.CharacterObject))
                            : null;

                    return new InquiryElement(
                        record.Id,
                        title,
                        portrait,
                        true,
                        string.Empty);
                })
                .ToList();

            MBInformationManager.ShowMultiSelectionInquiry(
                new MultiSelectionInquiryData(
                    L("SSP_LEADER_SELECT_TITLE", "Choose a leader"),
                    L("SSP_LEADER_SELECT_TEXT",
                        "Choose a leader to speak with."),
                    elements,
                    true,
                    1,
                    1,
                    L("SSP_SELECT", "Select"),
                    L("SSP_CANCEL", "Cancel"),
                    selected =>
                    {
                        if (selected == null || selected.Count == 0)
                            return;

                        string recordId =
                            selected[0].Identifier as string;

                        SlaveRecord record = leaders.FirstOrDefault(
                            r => r.Id == recordId);

                        if (record != null)
                            StartSlaveLeaderConversation(record);
                    },
                    selected => { },
                    string.Empty),
                true);
        }

        private void StartSlaveLeaderConversation(SlaveRecord record)
        {
            if (!IsPersuadableLeaderRecord(record) ||
                Hero.MainHero == null ||
                MobileParty.MainParty == null)
            {
                return;
            }

            Hero leader = Hero.FindFirst(
                h => h != null && h.StringId == record.HeroId);

            if (leader == null || !leader.IsAlive)
            {
                Notify(T(
                    "SSP_LEADER_NOT_AVAILABLE",
                    "That leader is no longer available."));
                return;
            }

            PartyBase playerParty = MobileParty.MainParty.Party;
            PartyBase targetParty = null;

            if (leader.PartyBelongedTo != null)
                targetParty = leader.PartyBelongedTo.Party;

            if (targetParty == null &&
                Settlement.CurrentSettlement != null)
            {
                targetParty = Settlement.CurrentSettlement.Party;
            }

            if (targetParty == null)
                targetParty = playerParty;

            if (playerParty == null || targetParty == null)
            {
                Notify(T(
                    "SSP_LEADER_CONVERSATION_FAILED",
                    "A conversation with this leader could not be started."));
                return;
            }

            _activeSlaveLeaderId = leader.StringId;

            try
            {
                Campaign.Current.CurrentConversationContext =
                    ConversationContext.Default;

                CampaignMapConversation.OpenConversation(
                    new ConversationCharacterData(
                        Hero.MainHero.CharacterObject,
                        playerParty),
                    new ConversationCharacterData(
                        leader.CharacterObject,
                        targetParty));
            }
            catch (Exception)
            {
                _activeSlaveLeaderId = null;
                Notify(T(
                    "SSP_LEADER_CONVERSATION_FAILED",
                    "A conversation with this leader could not be started."));
            }
        }

        private void RegisterSlaveLeaderDialogues(CampaignGameStarter starter)
        {
            starter.AddGameMenuOption(
                "ssp_yard_workers",
                "ssp_toggle_slave_freedom_purchases",
                "{=SSP_SLAVE_FREEDOM_TOGGLE}Allow automatic slave freedom purchases: {SSP_SLAVE_FREEDOM_STATE}",
                CanToggleSlaveFreedomPurchases,
                ToggleSlaveFreedomPurchases,
                false,
                6);

            starter.AddDialogLine(
                "ssp_lord_ransom_greeting_ruler",
                "start",
                "ssp_lord_ransom_options",
                "{=SSP_LORD_RANSOM_GREETING_RULER}Even a king may be held in chains. Name your price - my freedom is worth a crown's ransom.",
                () => IsCurrentCapturedLordRank(LordRank.Ruler),
                null,
                DialoguePriority + 20);

            starter.AddDialogLine(
                "ssp_lord_ransom_greeting_royal",
                "start",
                "ssp_lord_ransom_options",
                "{=SSP_LORD_RANSOM_GREETING_ROYAL}Blood royal does not languish in a cell. Let us speak of a ransom befitting my house.",
                () => IsCurrentCapturedLordRank(LordRank.RoyalFamily),
                null,
                DialoguePriority + 20);

            starter.AddDialogLine(
                "ssp_lord_ransom_greeting_clan",
                "start",
                "ssp_lord_ransom_options",
                "{=SSP_LORD_RANSOM_GREETING_CLAN}My clan will pay well to see its leader free. Hear my offer.",
                () => IsCurrentCapturedLordRank(LordRank.ClanLeader),
                null,
                DialoguePriority + 20);

            starter.AddDialogLine(
                "ssp_lord_ransom_greeting",
                "start",
                "ssp_lord_ransom_options",
                "{=SSP_LORD_RANSOM_GREETING}You hold me prisoner. I seek a chance to purchase my freedom.",
                () => IsCurrentCapturedLordRank(LordRank.RegularLord),
                null,
                DialoguePriority + 20);

            starter.AddPlayerLine(
                "ssp_lord_ransom_offer",
                "ssp_lord_ransom_options",
                "close_window",
                "{=SSP_LORD_RANSOM_OFFER}Pay {SSP_LORD_RANSOM_PRICE} denars, and I will release you.",
                CanOfferCapturedLordRansom,
                PayCapturedLordRansom,
                DialoguePriority + 20);

            starter.AddPlayerLine(
                "ssp_lord_ransom_decline",
                "ssp_lord_ransom_options",
                "close_window",
                "{=SSP_LORD_RANSOM_DECLINE}No ransom. You will remain my prisoner.",
                IsCurrentCapturedLordForRansom,
                EndCapturedLordRansomConversation,
                DialoguePriority + 20);

            starter.AddDialogLine(
                "ssp_slave_leader_start_ruler",
                "start",
                "ssp_slave_leader_options",
                "{=SSP_SLAVE_LEADER_START_RULER}You hold a king in bondage. Speak your mind - but crowns do not break easily.",
                () => IsCurrentSlaveLeaderRank(LordRank.Ruler),
                null,
                DialoguePriority);

            starter.AddDialogLine(
                "ssp_slave_leader_start_royal",
                "start",
                "ssp_slave_leader_options",
                "{=SSP_SLAVE_LEADER_START_ROYAL}I am blood of the royal house. Do not expect me to bend like a common lord.",
                () => IsCurrentSlaveLeaderRank(LordRank.RoyalFamily),
                null,
                DialoguePriority);

            starter.AddDialogLine(
                "ssp_slave_leader_start_clan",
                "start",
                "ssp_slave_leader_options",
                "{=SSP_SLAVE_LEADER_START_CLAN}I am the head of my clan. Whatever you intend, speak plainly.",
                () => IsCurrentSlaveLeaderRank(LordRank.ClanLeader),
                null,
                DialoguePriority);

            starter.AddDialogLine(
                "ssp_slave_leader_start",
                "start",
                "ssp_slave_leader_options",
                "{=SSP_SLAVE_LEADER_START}You have enslaved me. What more do you want of me?",
                () => IsCurrentSlaveLeaderRank(LordRank.RegularLord),
                null,
                DialoguePriority);

            starter.AddPlayerLine(
                "ssp_slave_leader_offer_ruler",
                "ssp_slave_leader_options",
                "ssp_slave_persuasion_begin",
                "{=SSP_SLAVE_LEADER_OFFER_RULER}Swear service to me. A king beneath my banner will find honor, not a chain.",
                () => CanOfferSlaveLeaderRecruitment() &&
                      GetLordRank(Hero.OneToOneConversationHero) == LordRank.Ruler,
                StartSlaveLeaderPersuasion,
                DialoguePriority);

            starter.AddPlayerLine(
                "ssp_slave_leader_offer_royal",
                "ssp_slave_leader_options",
                "ssp_slave_persuasion_begin",
                "{=SSP_SLAVE_LEADER_OFFER_ROYAL}Join me, and your royal blood will stand honored at my side - not shamed in a yard.",
                () => CanOfferSlaveLeaderRecruitment() &&
                      GetLordRank(Hero.OneToOneConversationHero) == LordRank.RoyalFamily,
                StartSlaveLeaderPersuasion,
                DialoguePriority);

            starter.AddPlayerLine(
                "ssp_slave_leader_offer_clan",
                "ssp_slave_leader_options",
                "ssp_slave_persuasion_begin",
                "{=SSP_SLAVE_LEADER_OFFER_CLAN}Swear your service - and your clan's respect - and I will grant you a place beneath my banner.",
                () => CanOfferSlaveLeaderRecruitment() &&
                      GetLordRank(Hero.OneToOneConversationHero) == LordRank.ClanLeader,
                StartSlaveLeaderPersuasion,
                DialoguePriority);

            starter.AddPlayerLine(
                "ssp_slave_leader_offer",
                "ssp_slave_leader_options",
                "ssp_slave_persuasion_begin",
                "{=SSP_SLAVE_LEADER_OFFER}Swear service to me, and I will grant you a place beneath my banner.",
                () => CanOfferSlaveLeaderRecruitment() &&
                      GetLordRank(Hero.OneToOneConversationHero) == LordRank.RegularLord,
                StartSlaveLeaderPersuasion,
                DialoguePriority);

            // خيار الفدية للورد الموجود كسجل عامل في ساحة اللاعب.
            starter.AddPlayerLine(
                "ssp_slave_leader_ransom",
                "ssp_slave_leader_options",
                "close_window",
                "{=SSP_SLAVE_LEADER_RANSOM_OFFER}Pay {SSP_LORD_RANSOM_PRICE} denars, and I will set you free.",
                CanOfferCapturedLordRansom,
                PayCapturedLordRansom,
                DialoguePriority + 20);

            starter.AddPlayerLine(
                "ssp_slave_leader_end",
                "ssp_slave_leader_options",
                "close_window",
                "{=SSP_SLAVE_LEADER_END}That is all for now.",
                IsCurrentSlaveLeader,
                EndSlaveLeaderConversation,
                DialoguePriority);

            starter.AddDialogLine(
                "ssp_slave_persuasion_unavailable",
                "ssp_slave_persuasion_begin",
                "ssp_slave_leader_options",
                "{=SSP_SLAVE_PERSUASION_UNAVAILABLE}We cannot discuss that right now.",
                () => !_slavePersuasionRunning,
                null,
                DialoguePriority);

            starter.AddDialogLine(
                "ssp_slave_persuasion_begin_ruler",
                "ssp_slave_persuasion_begin",
                "ssp_slave_persuasion_options",
                "{=SSP_SLAVE_PERSUASION_BEGIN_RULER}A king does not trade his crown for chains. If you would have me serve, give me a reason worthy of a king.",
                () => _slavePersuasionRunning &&
                      GetLordRank(Hero.OneToOneConversationHero) == LordRank.Ruler,
                null,
                DialoguePriority);

            starter.AddDialogLine(
                "ssp_slave_persuasion_begin_royal",
                "ssp_slave_persuasion_begin",
                "ssp_slave_persuasion_options",
                "{=SSP_SLAVE_PERSUASION_BEGIN_ROYAL}My blood has ruled for generations. One word from you must outweigh all of that - try.",
                () => _slavePersuasionRunning &&
                      GetLordRank(Hero.OneToOneConversationHero) == LordRank.RoyalFamily,
                null,
                DialoguePriority);

            starter.AddDialogLine(
                "ssp_slave_persuasion_begin_clan",
                "ssp_slave_persuasion_begin",
                "ssp_slave_persuasion_options",
                "{=SSP_SLAVE_PERSUASION_BEGIN_CLAN}My clan watches my choice. Give me a reason to swear to you that I will not regret.",
                () => _slavePersuasionRunning &&
                      GetLordRank(Hero.OneToOneConversationHero) == LordRank.ClanLeader,
                null,
                DialoguePriority);

            starter.AddDialogLine(
                "ssp_slave_persuasion_begin",
                "ssp_slave_persuasion_begin",
                "ssp_slave_persuasion_options",
                "{=SSP_SLAVE_PERSUASION_BEGIN}You have enslaved me. Why should I trust you? Give me a reason to serve you.",
                () => _slavePersuasionRunning &&
                      GetLordRank(Hero.OneToOneConversationHero) == LordRank.RegularLord,
                null,
                DialoguePriority);

            for (int i = 0; i < SlaveArgumentTexts.Length; i++)
            {
                int optionIndex = i;
                int optionStage = i / 4;

                starter.AddPlayerLine(
                    "ssp_slave_persuasion_argument_" + (i + 1),
                    "ssp_slave_persuasion_options",
                    "ssp_slave_persuasion_reaction",
                    SlaveArgumentTexts[i],
                    () =>
                        _slavePersuasionStage == optionStage &&
                        SlaveOptionExists(optionIndex),
                    MarkSlavePersuasionAttempt,
                    DialoguePriority,
                    (out TextObject hint) =>
                        SlaveOptionClickable(optionIndex, out hint),
                    () => _slavePersuasionOptions[optionIndex]);
            }

            starter.AddPlayerLine(
                "ssp_slave_persuasion_give_up",
                "ssp_slave_persuasion_options",
                "ssp_slave_persuasion_give_up_answer",
                "{=SSP_SLAVE_PERSUASION_GIVE_UP}I have nothing more to say.",
                () => _slavePersuasionRunning,
                EndSlaveLeaderPersuasion,
                DialoguePriority);

            starter.AddDialogLine(
                "ssp_slave_persuasion_give_up_answer",
                "ssp_slave_persuasion_give_up_answer",
                "ssp_slave_leader_options",
                "{=SSP_SLAVE_PERSUASION_GIVE_UP_ANSWER}Then we are done.",
                null,
                null,
                DialoguePriority);

            starter.AddDialogLine(
                "ssp_slave_persuasion_reaction",
                "ssp_slave_persuasion_reaction",
                "ssp_slave_persuasion_check",
                "{=!}{SSP_SLAVE_PERSUASION_REACTION}",
                SetSlavePersuasionReaction,
                AdvanceSlavePersuasionStage,
                DialoguePriority);

            starter.AddDialogLine(
                "ssp_slave_persuasion_success_ruler",
                "ssp_slave_persuasion_check",
                "close_window",
                "{=SSP_SLAVE_PERSUASION_SUCCESS_RULER}So be it. A king's word, once given, is iron. I will serve.",
                () => SlavePersuasionSucceeded() &&
                      GetLordRank(Hero.OneToOneConversationHero) == LordRank.Ruler,
                FinishSuccessfulSlavePersuasion,
                DialoguePriority);

            starter.AddDialogLine(
                "ssp_slave_persuasion_success_royal",
                "ssp_slave_persuasion_check",
                "close_window",
                "{=SSP_SLAVE_PERSUASION_SUCCESS_ROYAL}Then it is decided. My blood will not shame your banner.",
                () => SlavePersuasionSucceeded() &&
                      GetLordRank(Hero.OneToOneConversationHero) == LordRank.RoyalFamily,
                FinishSuccessfulSlavePersuasion,
                DialoguePriority);

            starter.AddDialogLine(
                "ssp_slave_persuasion_success_clan",
                "ssp_slave_persuasion_check",
                "close_window",
                "{=SSP_SLAVE_PERSUASION_SUCCESS_CLAN}Then it is settled. My clan and I are yours to command.",
                () => SlavePersuasionSucceeded() &&
                      GetLordRank(Hero.OneToOneConversationHero) == LordRank.ClanLeader,
                FinishSuccessfulSlavePersuasion,
                DialoguePriority);

            starter.AddDialogLine(
                "ssp_slave_persuasion_success",
                "ssp_slave_persuasion_check",
                "close_window",
                "{=SSP_SLAVE_PERSUASION_SUCCESS}Very well. I will serve under your banner.",
                () => SlavePersuasionSucceeded() &&
                      GetLordRank(Hero.OneToOneConversationHero) == LordRank.RegularLord,
                FinishSuccessfulSlavePersuasion,
                DialoguePriority);

            starter.AddDialogLine(
                "ssp_slave_persuasion_failed",
                "ssp_slave_persuasion_check",
                "ssp_slave_leader_options",
                "{=SSP_SLAVE_PERSUASION_FAILED}No. You have not convinced me.",
                SlavePersuasionFailed,
                EndSlaveLeaderPersuasion,
                DialoguePriority);

            starter.AddDialogLine(
                "ssp_slave_persuasion_continue",
                "ssp_slave_persuasion_check",
                "ssp_slave_persuasion_options",
                "{=SSP_SLAVE_PERSUASION_CONTINUE}I am listening. What else do you have to say?",
                SlavePersuasionCanContinue,
                null,
                DialoguePriority);
        }

        private void ToggleSlaveFreedomPurchases(MenuCallbackArgs args)
        {
            if (GetCurrentOwnedSettlement() == null)
                return;

            _allowSlaveFreedomPurchases = !_allowSlaveFreedomPurchases;
            SetSlaveFreedomToggleText();

            // أعد تقييم خيارات القائمة ونص الخيار مباشرةً.
            GameMenu.SwitchToMenu("ssp_yard_workers");

            TextObject state = _allowSlaveFreedomPurchases
                ? T("SSP_SLAVE_FREEDOM_ON", "Allowed")
                : T("SSP_SLAVE_FREEDOM_OFF", "Prevented");

            TextObject message = T(
                "SSP_SLAVE_FREEDOM_TOGGLED",
                "Automatic freedom purchases are now {STATE}.");

            message.SetTextVariable("STATE", state);
            Notify(message);
        }

        private void SetSlaveFreedomToggleText()
        {
            TextObject state = _allowSlaveFreedomPurchases
                ? T("SSP_SLAVE_FREEDOM_ON", "Allowed")
                : T("SSP_SLAVE_FREEDOM_OFF", "Prevented");

            MBTextManager.SetTextVariable(
                "SSP_SLAVE_FREEDOM_STATE",
                state,
                false);
        }

        private bool IsCurrentCapturedLordForRansom()
        {
            Hero hero = Hero.OneToOneConversationHero;

            if (hero == null ||
                !hero.IsAlive ||
                !hero.IsPrisoner ||
                hero.Clan == null ||
                hero.CharacterObject == null ||
                FindWorkingLeaderRecord(hero) != null)
            {
                return false;
            }

            return IsHeroHeldByPlayer(hero);
        }

        private bool IsHeroHeldByPlayer(Hero hero)
        {
            if (hero == null ||
                hero.CharacterObject == null ||
                Clan.PlayerClan == null)
            {
                return false;
            }

            CharacterObject character = hero.CharacterObject;

            if (MobileParty.MainParty != null &&
                MobileParty.MainParty.PrisonRoster != null &&
                MobileParty.MainParty.PrisonRoster.GetTroopCount(character) > 0)
            {
                return true;
            }

            foreach (Settlement settlement in Settlement.All)
            {
                if (settlement == null ||
                    settlement.OwnerClan != Clan.PlayerClan ||
                    settlement.Party == null ||
                    settlement.Party.PrisonRoster == null)
                {
                    continue;
                }

                if (settlement.Party.PrisonRoster.GetTroopCount(character) > 0)
                    return true;
            }

            return false;
        }

        private bool CanOfferCapturedLordRansom()
        {
            MBTextManager.SetTextVariable(
                "SSP_LORD_RANSOM_PRICE",
                "0",
                false);

            Hero hero = Hero.OneToOneConversationHero;

            if (hero == null ||
                !hero.IsAlive ||
                hero.Clan == null ||
                hero.CharacterObject == null ||
                Hero.MainHero == null)
            {
                return false;
            }

            SlaveRecord workingRecord =
                FindWorkingLeaderRecord(hero);

            Settlement currentSettlement =
                Settlement.CurrentSettlement;

            bool isWorkingInCurrentPlayerYard =
                workingRecord != null &&
                IsCurrentSlaveLeader() &&
                currentSettlement != null &&
                Clan.PlayerClan != null &&
                currentSettlement.OwnerClan == Clan.PlayerClan &&
                workingRecord.SettlementId == currentSettlement.StringId;

            bool isHeldAsPlayerPrisoner =
                IsCurrentCapturedLordForRansom();

            if (!isWorkingInCurrentPlayerYard &&
                !isHeldAsPlayerPrisoner)
            {
                return false;
            }

            int ransom = GetLordRansomPrice(hero);

            if (ransom <= 0)
                return false;

            MBTextManager.SetTextVariable(
                "SSP_LORD_RANSOM_PRICE",
                ransom.ToString(CultureInfo.InvariantCulture),
                false);

            return hero.Gold >= ransom;
        }
        private const string GeneratedSlaveTroopPrefix = "ssp_slave_";

        private static bool IsGeneratedSlaveTroop(CharacterObject character)
        {
            if (character == null ||
                character.IsHero ||
                character.IsTemplate ||
                character.IsMounted ||
                string.IsNullOrEmpty(character.StringId) ||
                character.Culture == null ||
                string.IsNullOrEmpty(character.Culture.StringId))
            {
                return false;
            }

            return string.Equals(
                character.StringId,
                GeneratedSlaveTroopPrefix + character.Culture.StringId,
                StringComparison.Ordinal);
        }

        private static CharacterObject GetGeneratedSlaveTroop(
            CultureObject culture)
        {
            if (culture == null ||
                string.IsNullOrEmpty(culture.StringId))
            {
                return null;
            }

            CharacterObject character =
                CharacterObject.Find(
                    GeneratedSlaveTroopPrefix + culture.StringId);

            if (!IsGeneratedSlaveTroop(character) ||
                character.Culture == null ||
                !string.Equals(
                    character.Culture.StringId,
                    culture.StringId,
                    StringComparison.Ordinal))
            {
                return null;
            }

            return character;
        }
        // ==== فئات العبيد: رجال / نساء / أطفال + الوحدات الاحتياطية ====

        internal enum SlaveTroopCategory
        {
            Men = 0,
            Women = 1,
            Children = 2
        }

        private const string WomenSlaveTroopPrefix = "ssp_slave_women_";
        private const string ChildrenSlaveTroopPrefix = "ssp_slave_children_";
        private const string FallbackSlaveTroopPrefix = "ssp_slave_fallback_";

        private static bool IsBasicSlaveTroopShape(CharacterObject character)
        {
            return character != null &&
                   !character.IsHero &&
                   !character.IsTemplate &&
                   !character.IsMounted &&
                   !string.IsNullOrEmpty(character.StringId);
        }

        private static bool IsCategorySlaveTroop(
            CharacterObject character,
            string prefix,
            string cultureId)
        {
            if (!IsBasicSlaveTroopShape(character) ||
                string.IsNullOrEmpty(cultureId))
            {
                return false;
            }

            string id = character.StringId;

            foreach (string middle in new[] { string.Empty, "t2_", "t3_" })
            {
                if (string.Equals(
                        id,
                        prefix + middle + cultureId,
                        StringComparison.Ordinal))
                {
                    return true;
                }
            }

            return false;
        }

        private static bool IsFallbackSlaveTroop(CharacterObject character)
        {
            if (!IsBasicSlaveTroopShape(character) ||
                !character.StringId.StartsWith(
                    FallbackSlaveTroopPrefix,
                    StringComparison.Ordinal))
            {
                return false;
            }

            string rest = character.StringId.Substring(
                FallbackSlaveTroopPrefix.Length);

            return string.Equals(rest, "men", StringComparison.Ordinal) ||
                   string.Equals(rest, "men_t2", StringComparison.Ordinal) ||
                   string.Equals(rest, "men_t3", StringComparison.Ordinal) ||
                   string.Equals(rest, "women", StringComparison.Ordinal) ||
                   string.Equals(rest, "women_t2", StringComparison.Ordinal) ||
                   string.Equals(rest, "women_t3", StringComparison.Ordinal) ||
                   string.Equals(rest, "children", StringComparison.Ordinal) ||
                   string.Equals(rest, "children_t2", StringComparison.Ordinal) ||
                   string.Equals(rest, "children_t3", StringComparison.Ordinal);
        }

        /// <summary>
        /// أي وحدة تابعة لنظام العبيد: رجال الثقافة (ssp_slave_{culture})،
        /// أو نساء/أطفال الثقافة، أو الوحدات الاحتياطية بدون ثقافة.
        /// </summary>
        private static bool IsSlaveSystemTroop(CharacterObject character)
        {
            if (IsGeneratedSlaveTroop(character))
                return true;

            if (!IsBasicSlaveTroopShape(character) ||
                character.Culture == null ||
                string.IsNullOrEmpty(character.Culture.StringId))
            {
                return false;
            }

            string cultureId = character.Culture.StringId;

            return IsCategorySlaveTroop(character, WomenSlaveTroopPrefix, cultureId) ||
                   IsCategorySlaveTroop(character, ChildrenSlaveTroopPrefix, cultureId) ||
                   IsFallbackSlaveTroop(character);
        }

        private static CharacterObject FindSlaveTroop(string troopId)
        {
            if (string.IsNullOrEmpty(troopId))
                return null;

            CharacterObject character = CharacterObject.Find(troopId);

            return IsBasicSlaveTroopShape(character) ? character : null;
        }

        private static CharacterObject GetCategorySlaveTroop(
            CultureObject culture,
            SlaveTroopCategory category)
        {
            if (culture == null ||
                string.IsNullOrEmpty(culture.StringId))
            {
                return null;
            }

            if (category == SlaveTroopCategory.Men)
                return GetGeneratedSlaveTroop(culture);

            string prefix =
                category == SlaveTroopCategory.Women
                    ? WomenSlaveTroopPrefix
                    : ChildrenSlaveTroopPrefix;

            CharacterObject troop =
                FindSlaveTroop(prefix + culture.StringId);

            if (troop == null ||
                troop.Culture == null ||
                !string.Equals(
                    troop.Culture.StringId,
                    culture.StringId,
                    StringComparison.Ordinal))
            {
                return null;
            }

            return troop;
        }

        private static CharacterObject GetFallbackSlaveTroop(
            SlaveTroopCategory category)
        {
            string suffix;

            switch (category)
            {
                case SlaveTroopCategory.Women:
                    suffix = "women";
                    break;
                case SlaveTroopCategory.Children:
                    suffix = "children";
                    break;
                default:
                    suffix = "men";
                    break;
            }

            CharacterObject troop =
                FindSlaveTroop(FallbackSlaveTroopPrefix + suffix);

            return IsFallbackSlaveTroop(troop) ? troop : null;
        }

        /// <summary>
        /// وحدة العبيد التي تتحول إليها صفقات السوق. تُفضَّل وحدات الثقافة
        /// (رجال/نساء/أطفال عشوائيًا)، وتُستخدم الوحدات الاحتياطية بدون
        /// ثقافة فقط عندما لا يتعرف المود على ثقافة السوق.
        /// </summary>
        private static CharacterObject GetMarketSlaveTroop(CultureObject culture)
        {
            SlaveTroopCategory category =
                (SlaveTroopCategory)MBRandom.RandomInt(3);

            CharacterObject troop =
                GetCategorySlaveTroop(culture, category);

            if (troop != null)
                return troop;

            // الثقافة معروفة لدى المود لكن لا تملك هذه الفئة — رجالها.
            CharacterObject men = GetGeneratedSlaveTroop(culture);

            if (men != null)
                return men;

            // المود لا يعرف هذه الثقافة إطلاقًا — الوحدات الاحتياطية.
            return GetFallbackSlaveTroop(category) ??
                   GetFallbackSlaveTroop(SlaveTroopCategory.Men);
        }

        /// <summary>
        /// كل وحدات العبيد المتاحة لسوق هذه الثقافة: رجال/نساء/أطفال
        /// الثقافة المعروفة، أو الثلاثة الاحتياطية إذا لم يتعرّف المود
        /// على الثقافة (مثل ممالك أضافتها مودات أخرى).
        /// </summary>
        private static List<CharacterObject> GetAllMarketSlaveTroops(
            CultureObject culture)
        {
            List<CharacterObject> troops =
                new List<CharacterObject>();

            bool cultureKnown = GetGeneratedSlaveTroop(culture) != null;

            SlaveTroopCategory[] categories =
            {
                SlaveTroopCategory.Men,
                SlaveTroopCategory.Women,
                SlaveTroopCategory.Children
            };

            foreach (SlaveTroopCategory category in categories)
            {
                CharacterObject troop =
                    GetCategorySlaveTroop(culture, category);

                if (troop != null)
                {
                    troops.Add(troop);
                    continue;
                }

                if (!cultureKnown)
                {
                    CharacterObject fallback =
                        GetFallbackSlaveTroop(category);

                    if (fallback != null)
                        troops.Add(fallback);
                }
            }

            return troops;
        }

        /// <summary>
        /// وحدة العبيد المرجعية للأسعار (ثابتة لا عشوائية): رجال الثقافة
        /// ثم رجال الوحدات الاحتياطية.
        /// </summary>
        private static CharacterObject GetReferenceSlaveTroop(
            CultureObject culture)
        {
            return GetCategorySlaveTroop(culture, SlaveTroopCategory.Men) ??
                   GetFallbackSlaveTroop(SlaveTroopCategory.Men);
        }

        private int GetLordRansomPrice(Hero hero)
        {
            if (hero == null || hero.CharacterObject == null)
                return 0;

            long marketValue = GetMarketValue(hero.CharacterObject);

            if (marketValue <= 0)
                return 0;

            int clanTier = hero.Clan != null
                ? Math.Max(0, Math.Min(6, hero.Clan.Tier))
                : 0;

            long rankAdjustedMarketValue =
                marketValue * (100L + clanTier * 25L) / 100L;

            long ransom = rankAdjustedMarketValue * 2L;

            return (int)Math.Min(
                ransom,
                (long)int.MaxValue);
        }

        private void PayCapturedLordRansom()
        {
            Hero captive = Hero.OneToOneConversationHero;
            SlaveRecord workingRecord =
                FindWorkingLeaderRecord(captive);

            if (!CanOfferCapturedLordRansom() ||
                captive == null ||
                Hero.MainHero == null)
            {
                Notify(T(
                    "SSP_LORD_RANSOM_FAILED",
                    "The ransom could not be completed."));

                EndCapturedLordRansomConversation();
                return;
            }

            int ransom = GetLordRansomPrice(captive);
            bool paid = false;

            try
            {
                GiveGoldAction.ApplyBetweenCharacters(
                    captive,
                    Hero.MainHero,
                    ransom,
                    true);

                paid = true;

                // تحرير اللعبة الفعلي، وليس مجرد حذف سجل العبد أو عرض رسالة.
                EndCaptivityAction.ApplyByReleasedByChoice(
                    captive,
                    Hero.MainHero);

                if (captive.IsPrisoner)
                {
                    throw new InvalidOperationException(
                        "The captured lord was not released.");
                }

                // إذا كان اللورد عاملًا في ساحة، احذف سجل استعباده بعد تأكيد تحريره.
                if (workingRecord != null)
                    _slaves.Remove(workingRecord);

                TextObject message = T(
                    "SSP_LORD_RANSOM_PAID",
                    "{HERO} paid {PRICE} denars and was released.");

                message.SetTextVariable("HERO", captive.Name);
                message.SetTextVariable("PRICE", ransom);
                Notify(message);
            }
            catch (Exception)
            {
                if (paid)
                {
                    try
                    {
                        GiveGoldAction.ApplyBetweenCharacters(
                            Hero.MainHero,
                            captive,
                            ransom,
                            true);
                    }
                    catch
                    {
                        // لا نكرر العملية تلقائيًا إذا فشل الاسترجاع الجزئي.
                    }
                }

                Notify(T(
                    "SSP_LORD_RANSOM_FAILED",
                    "The ransom could not be completed."));
            }
            finally
            {
                EndCapturedLordRansomConversation();
            }
        }

        private void EndCapturedLordRansomConversation()
        {
            if (PlayerEncounter.Current != null)
                PlayerEncounter.Finish(true);
        }
        private bool IsCurrentSlaveLeader()
        {
            Hero hero = Hero.OneToOneConversationHero;

            return hero != null &&
                   !string.IsNullOrEmpty(_activeSlaveLeaderId) &&
                   hero.StringId == _activeSlaveLeaderId &&
                   FindWorkingLeaderRecord(hero) != null;
        }

        private static bool IsKing(Hero hero)
        {
            return hero != null &&
                   hero.Clan != null &&
                   hero.Clan.Kingdom != null &&
                   hero.Clan.Kingdom.Leader == hero;
        }

        // ==== الرتب: تُحدَّد من المنصب الفعلي داخل المملكة وليس من ====
        // ==== قوة الكلان. شكل الكلان (Tier) عامل نفوذ منفصل فقط. ====

        internal enum LordRank
        {
            RegularLord = 0,
            ClanLeader = 1,
            RoyalFamily = 2,
            Ruler = 3
        }

        internal static LordRank GetLordRank(Hero hero)
        {
            if (hero == null)
                return LordRank.RegularLord;

            if (IsKing(hero))
                return LordRank.Ruler;

            Clan clan = hero.Clan;

            if (clan == null)
                return LordRank.RegularLord;

            // ولي العهد أو أي فرد من العائلة الحاكمة: قائد المملكة ينتمي
            // لنفس الكلان، وباستثناء قائد الكلان نفسه.
            Kingdom kingdom = clan.Kingdom;

            if (kingdom != null &&
                kingdom.Leader != null &&
                kingdom.Leader.Clan == clan &&
                hero != clan.Leader)
            {
                return LordRank.RoyalFamily;
            }

            if (clan.Leader == hero)
                return LordRank.ClanLeader;

            return LordRank.RegularLord;
        }

        private bool IsCurrentSlaveLeaderRank(LordRank rank)
        {
            return IsCurrentSlaveLeader() &&
                   GetLordRank(Hero.OneToOneConversationHero) == rank;
        }

        private bool IsCurrentCapturedLordRank(LordRank rank)
        {
            return IsCurrentCapturedLordForRansom() &&
                   GetLordRank(Hero.OneToOneConversationHero) == rank;
        }

        /// <summary>
        /// مضاعف صعوبة الإقناع حسب الرتبة والنفوذ: الملك أصعب إقناعًا
        /// من ولي العهد، ثم زعيم الكلان، ثم اللورد العادي. شكل الكلان
        /// (Tier) يضيف تأثيرًا خفيفًا على النفوذ فقط دون تغيير الرتبة.
        /// </summary>
        private static float GetRankPersuasionMultiplier(Hero hero)
        {
            if (hero == null)
                return 1.0f;

            float rankFactor;

            switch (GetLordRank(hero))
            {
                case LordRank.Ruler:
                    rankFactor = 0.70f;
                    break;
                case LordRank.RoyalFamily:
                    rankFactor = 0.80f;
                    break;
                case LordRank.ClanLeader:
                    rankFactor = 0.90f;
                    break;
                default:
                    rankFactor = 1.0f;
                    break;
            }

            int tier = hero.Clan != null
                ? Math.Max(0, Math.Min(6, hero.Clan.Tier))
                : 0;

            return rankFactor * (1.0f - tier * 0.01f);
        }

        /// <summary>
        /// عقوبة العلاقات عند استعباد اللورد تزداد بمنصبه: استعباد
        /// ملك يغضب مملكته ثلاثة أضعاف اللورد العادي.
        /// </summary>
        private static int GetRankRelationPenalty(Hero hero)
        {
            switch (GetLordRank(hero))
            {
                case LordRank.Ruler:
                    return EnslavedLordRelationPenalty * 3;
                case LordRank.RoyalFamily:
                    return EnslavedLordRelationPenalty * 2;
                case LordRank.ClanLeader:
                    return EnslavedLordRelationPenalty +
                           EnslavedLordRelationPenalty / 2;
                default:
                    return EnslavedLordRelationPenalty;
            }
        }

        /// <summary>
        /// مكافأة إقناع اللورد وتجنيده تزداد بمنصبه: إقناع ملك أو
        /// ولي عهد يمنح شهرة ونفوذًا أكبر من اللورد العادي.
        /// </summary>
        private static void ApplyRecruitmentRankReward(Hero hero)
        {
            int renown;
            int influence;

            switch (GetLordRank(hero))
            {
                case LordRank.Ruler:
                    renown = 50;
                    influence = 100;
                    break;
                case LordRank.RoyalFamily:
                    renown = 30;
                    influence = 60;
                    break;
                case LordRank.ClanLeader:
                    renown = 20;
                    influence = 40;
                    break;
                default:
                    renown = 10;
                    influence = 20;
                    break;
            }

            try
            {
                GainRenownAction.Apply(Hero.MainHero, renown, false);
            }
            catch
            {
            }

            try
            {
                if (Clan.PlayerClan != null &&
                    Clan.PlayerClan.Kingdom != null)
                {
                    ChangeClanInfluenceAction.Apply(
                        Clan.PlayerClan,
                        influence);
                }
            }
            catch
            {
            }
        }



        private static Clan FindKingdomSuccessorClan(Hero king)
        {
            Kingdom kingdom =
                king != null && king.Clan != null
                    ? king.Clan.Kingdom
                    : null;

            if (kingdom == null)
                return null;

            return kingdom.Clans
                .Where(clan =>
                    clan != null &&
                    clan != king.Clan &&
                    clan != Clan.PlayerClan &&
                    clan.Leader != null &&
                    clan.Leader.IsAlive)
                .OrderByDescending(clan => clan.Influence)
                .ThenByDescending(clan => clan.Tier)
                .FirstOrDefault();
        }

        private static Hero FindKingClanSuccessor(Hero king)
        {
            if (king == null || king.Clan == null)
                return null;

            return Hero.AllAliveHeroes
                .Where(candidate =>
                    candidate != null &&
                    candidate != king &&
                    candidate.IsAlive &&
                    !candidate.IsPrisoner &&
                    candidate.PartyBelongedToAsPrisoner == null &&
                    candidate.CompanionOf == null &&
                    candidate.Clan == king.Clan &&
                    candidate.Age >= 18f)
                .OrderByDescending(candidate =>
                    candidate.GetSkillValue(DefaultSkills.Leadership))
                .ThenByDescending(candidate => candidate.Age)
                .FirstOrDefault();
        }

        private bool CanOfferSlaveLeaderRecruitment()
        {
            Hero hero = Hero.OneToOneConversationHero;

            if (!IsCurrentSlaveLeader() ||
                hero == null ||
                string.IsNullOrEmpty(hero.StringId) ||
                _attemptedLeaderIds.Contains(hero.StringId) ||
                !HasCompanionSlot() ||
                hero.CompanionOf == Clan.PlayerClan)
            {
                return false;
            }

            if (!IsKing(hero))
                return true;

            Kingdom kingdom = hero.Clan.Kingdom;

            return kingdom != null &&
                   kingdom.RulingClan == hero.Clan &&
                   FindKingdomSuccessorClan(hero) != null &&
                   FindKingClanSuccessor(hero) != null;
        }
        private bool HasCompanionSlot()
        {
            return Clan.PlayerClan != null &&
                   MobileParty.MainParty != null &&
                   Clan.PlayerClan.Companions.Count <
                   Clan.PlayerClan.CompanionLimit;
        }

        private void StartSlaveLeaderPersuasion()
        {
            Hero hero = Hero.OneToOneConversationHero;

            if (!CanOfferSlaveLeaderRecruitment() ||
                Campaign.Current == null ||
                Campaign.Current.ConversationManager == null)
            {
                return;
            }

            SlaveRecord persuasionTarget = FindWorkingLeaderRecord(hero);

            if (persuasionTarget == null)
                return;

            if (Campaign.Current.Models.PersuasionModel == null ||
                Campaign.Current.Models.PersuasionModel.GetType() !=
                    typeof(DefaultPersuasionModel))
            {
                Notify(T(
                    "SSP_SLAVE_PERSUASION_MODEL_UNAVAILABLE",
                    "Slave-leader persuasion is unavailable with the current persuasion model."));
                return;
            }

            if (_slavePersuasionRunning ||
                ConversationManager.GetPersuasionIsActive())
            {
                return;
            }

            try
            {
                _slavePersuasionStage = 0;
                _slavePersuasionHeroId = hero.StringId;
                _slavePersuasionOptions =
                    new PersuasionOptionArgs[SlaveArgumentTexts.Length];

                for (int i = 0; i < SlaveArgumentTexts.Length; i++)
                {
                    int position = i % 4;
                    SkillObject skill;
                    TraitObject trait;

                    if (position == 0)
                    {
                        skill = DefaultSkills.Charm;
                        trait = DefaultTraits.Mercy;
                    }
                    else if (position == 1)
                    {
                        skill = DefaultSkills.Roguery;
                        trait = DefaultTraits.Calculating;
                    }
                    else if (position == 2)
                    {
                        skill = DefaultSkills.Charm;
                        trait = DefaultTraits.Honor;
                    }
                    else
                    {
                        skill = DefaultSkills.Roguery;
                        trait = DefaultTraits.Calculating;
                    }

                    _slavePersuasionOptions[i] =
                        new PersuasionOptionArgs(
                            skill,
                            trait,
                            TraitEffect.Positive,
                            PersuasionArgumentStrength.Normal,
                            true,
                            new TextObject(SlaveArgumentTexts[i]));
                }

                ActiveSlavePersuasionOptions.Clear();
                ActiveSlavePersuasionChances.Clear();

                Hero player = Hero.MainHero;

                if (player == null)
                {
                    throw new InvalidOperationException(
                        "The player hero is unavailable.");
                }

                int charm = Math.Max(
                    0,
                    Math.Min(
                        300,
                        player.GetSkillValue(DefaultSkills.Charm)));

                int roguery = Math.Max(
                    0,
                    Math.Min(
                        300,
                        player.GetSkillValue(DefaultSkills.Roguery)));

                const float baseChance = 0.03f;
                const float maxChance = MaxSkillPersuasionChance;

                float loyaltyFactor =
                    ClampStat(persuasionTarget.Loyalty) / 100f;

                float fearFactor =
                    ClampStat(persuasionTarget.Fear) / 100f;

                // الرتبة تخفض الحصيلة فوق الحد الأدنى فقط: ملوك
                // وأمراء أصعب إقناعًا من اللورد العادي.
                float rankMultiplier =
                    GetRankPersuasionMultiplier(hero);

                for (int i = 0; i < _slavePersuasionOptions.Length; i++)
                {
                    PersuasionOptionArgs option =
                        _slavePersuasionOptions[i];

                    int position = i % 4;
                    bool charmOption = position == 0 || position == 2;

                    float skillBonus = charmOption
                        ? charm * 0.0012f + roguery * 0.0008f
                        : roguery * 0.0012f + charm * 0.0008f;

                    float randomBonus =
                        MBRandom.RandomFloat * 0.10f;

                    float chance =
                        baseChance +
                        skillBonus +
                        randomBonus +
                        loyaltyFactor * MaxLoyaltyPersuasionBonus -
                        fearFactor * MaxFearPersuasionPenalty;

                    // على غرار Better Bandits: لا تنخفض الحجة عن الاحتمال الأساسي.
                    chance = Math.Max(
                        baseChance,
                        Math.Min(maxChance, chance));

                    chance = baseChance +
                        (chance - baseChance) * rankMultiplier;

                    ActiveSlavePersuasionOptions.Add(option);
                    ActiveSlavePersuasionChances.Add(option, chance);
                }

                ConversationManager.StartPersuasion(
                    3f,
                    1f,
                    0f,
                    2f,
                    1f,
                    0f,
                    GetLordRank(hero) == LordRank.RegularLord
                        ? PersuasionDifficulty.Medium
                        : PersuasionDifficulty.Hard);

                _slavePersuasionRunning = true;

                Campaign.Current.ConversationManager.ConversationEndOneShot +=
                    EndSlaveLeaderPersuasion;
            }
            catch (Exception)
            {
                EndSlaveLeaderPersuasion();

                Notify(T(
                    "SSP_SLAVE_PERSUASION_START_FAILED",
                    "The persuasion attempt could not be started."));
            }
        }

        private bool SlaveOptionExists(int index)
        {
            return _slavePersuasionRunning &&
                   _slavePersuasionOptions != null &&
                   index >= 0 &&
                   index < _slavePersuasionOptions.Length &&
                   _slavePersuasionOptions[index] != null;
        }

        private bool SlaveOptionClickable(
            int index,
            out TextObject hint)
        {
            hint = null;

            if (!SlaveOptionExists(index))
                return false;

            if (_slavePersuasionOptions[index].IsBlocked)
            {
                hint = T(
                    "SSP_SLAVE_PERSUASION_USED",
                    "You have already used this argument.");
                return false;
            }

            return true;
        }

        private void MarkSlavePersuasionAttempt()
        {
            if (!_slavePersuasionRunning ||
                string.IsNullOrEmpty(_slavePersuasionHeroId))
            {
                return;
            }

            if (!_attemptedLeaderIds.Contains(
                    _slavePersuasionHeroId))
            {
                _attemptedLeaderIds.Add(
                    _slavePersuasionHeroId);
            }
        }

        private void AdvanceSlavePersuasionStage()
        {
            if (_slavePersuasionRunning &&
                _slavePersuasionStage < 4)
            {
                _slavePersuasionStage++;
            }
        }

        private bool SetSlavePersuasionReaction()
        {
            if (!_slavePersuasionRunning ||
                !ConversationManager.GetPersuasionIsActive())
            {
                return false;
            }

            var last = ConversationManager
                .GetPersuasionChosenOptions()
                .LastOrDefault();

            if (last == null)
                return false;

            string reaction;

            switch (last.Item2)
            {
                case PersuasionOptionResult.CriticalSuccess:
                    reaction =
                        "{=SSP_SLAVE_PERSUASION_REACT_CRIT_SUCCESS}" +
                        "I cannot argue with that.";
                    break;

                case PersuasionOptionResult.Success:
                    reaction =
                        "{=SSP_SLAVE_PERSUASION_REACT_SUCCESS}" +
                        "Perhaps there is truth in what you say.";
                    break;

                case PersuasionOptionResult.CriticalFailure:
                    reaction =
                        "{=SSP_SLAVE_PERSUASION_REACT_CRIT_FAIL}" +
                        "No. I have heard enough.";
                    break;

                default:
                    reaction =
                        "{=SSP_SLAVE_PERSUASION_REACT_FAIL}" +
                        "I am not convinced.";
                    break;
            }

            MBTextManager.SetTextVariable(
                "SSP_SLAVE_PERSUASION_REACTION",
                new TextObject(reaction),
                false);

            return true;
        }

        private bool SlavePersuasionSucceeded()
        {
            return _slavePersuasionRunning &&
                   ConversationManager.GetPersuasionIsActive() &&
                   ConversationManager.GetPersuasionProgressSatisfied();
        }

        private bool SlavePersuasionFailed()
        {
            if (!_slavePersuasionRunning ||
                !ConversationManager.GetPersuasionIsActive() ||
                SlavePersuasionSucceeded())
            {
                return false;
            }

            var last = ConversationManager
                .GetPersuasionChosenOptions()
                .LastOrDefault();

            if (last != null &&
                last.Item2 == PersuasionOptionResult.CriticalFailure)
            {
                return true;
            }

            return _slavePersuasionStage >= 4;
        }

        private bool SlavePersuasionCanContinue()
        {
            return _slavePersuasionRunning &&
                   ConversationManager.GetPersuasionIsActive() &&
                   !SlavePersuasionSucceeded() &&
                   !SlavePersuasionFailed();
        }

        private void FinishSuccessfulSlavePersuasion()
        {
            Hero hero = Hero.OneToOneConversationHero;
            SlaveRecord record = FindWorkingLeaderRecord(hero);

            if (hero == null ||
                record == null ||
                Clan.PlayerClan == null ||
                MobileParty.MainParty == null ||
                !HasCompanionSlot())
            {
                EndSlaveLeaderPersuasion();

                Notify(T(
                    "SSP_SLAVE_RECRUIT_FAILED",
                    "The lord could not be persuaded to enter your service."));
                return;
            }

            bool isKing = IsKing(hero);
            Clan originalClan = hero.Clan;

            // احفظ المملكة قبل AddCompanionAction، لأنه قد يغيّر عشيرة اللورد.
            Kingdom originalKingdom =
                originalClan != null ? originalClan.Kingdom : null;

            Kingdom kingdom = isKing ? originalKingdom : null;

            Clan originalRulingClan =
                kingdom != null ? kingdom.RulingClan : null;

            Clan kingdomSuccessor = isKing
                ? FindKingdomSuccessorClan(hero)
                : null;

            Hero clanSuccessor = isKing
                ? FindKingClanSuccessor(hero)
                : null;

            if (isKing &&
                (kingdom == null ||
                 originalClan == null ||
                 originalRulingClan != originalClan ||
                 kingdomSuccessor == null ||
                 clanSuccessor == null))
            {
                EndSlaveLeaderPersuasion();

                Notify(T(
                    "SSP_SLAVE_RECRUIT_FAILED",
                    "The king cannot be recruited because a safe succession is unavailable."));
                return;
            }

            try
            {
                if (isKing)
                {
                    ChangeRulingClanAction.Apply(
                        kingdom,
                        kingdomSuccessor);

                    ChangeClanLeaderAction.ApplyWithSelectedNewLeader(
                        originalClan,
                        clanSuccessor);

                    if (kingdom.RulingClan != kingdomSuccessor ||
                        originalClan.Leader == hero)
                    {
                        throw new InvalidOperationException(
                            "Kingdom or clan succession was not confirmed.");
                    }
                }

                if (hero.IsPrisoner)
                {
                    EndCaptivityAction.ApplyByReleasedByChoice(
                        hero,
                        Hero.MainHero);
                }

                if (hero.IsPrisoner)
                {
                    throw new InvalidOperationException(
                        "The lord could not be released from captivity.");
                }

                AddCompanionAction.Apply(
                    Clan.PlayerClan,
                    hero);

                AddHeroToPartyAction.Apply(
                    hero,
                    MobileParty.MainParty,
                    false);

                SlaveLeaderNameMarkerPatch.RegisterRecruitedHero(hero);

                // المكافأة تزداد بمنصبه: إقناع ملك أو ولي عهد يمنح
                // شهرة ونفوذًا أكبر من اللورد العادي.
                ApplyRecruitmentRankReward(hero);

                if (hero.CompanionOf != Clan.PlayerClan ||
                    hero.PartyBelongedTo != MobileParty.MainParty)
                {
                    throw new InvalidOperationException(
                        "The lord was not added to the player's party.");
                }

                // خسارة إضافية عند انضمامه للاعب، محسوبة مقابل مملكته السابقة.
                ApplyEnslavedLordReputationPenalty(
                    hero,
                    originalKingdom);

                _slaves.Remove(record);

                if (isKing)
                {
                    TextObject message = T(
                        "SSP_SLAVE_KING_RECRUIT_SUCCESS",
                        "{HERO} is now your companion. {SUCCESSOR} rules {KINGDOM}.");

                    message.SetTextVariable("HERO", hero.Name);
                    message.SetTextVariable(
                        "SUCCESSOR",
                        kingdomSuccessor.Name);
                    message.SetTextVariable("KINGDOM", kingdom.Name);
                    Notify(message);
                }
                else
                {
                    TextObject message = T(
                        "SSP_SLAVE_RECRUIT_SUCCESS",
                        "{HERO} has entered your service.");

                    message.SetTextVariable("HERO", hero.Name);
                    Notify(message);
                }
            }
            catch (Exception)
            {
                if (isKing &&
                    hero.IsAlive &&
                    hero.Clan == originalClan &&
                    hero.CompanionOf != Clan.PlayerClan)
                {
                    try
                    {
                        if (originalClan.Leader != hero)
                        {
                            ChangeClanLeaderAction.ApplyWithSelectedNewLeader(
                                originalClan,
                                hero);
                        }
                    }
                    catch
                    {
                    }

                    try
                    {
                        if (kingdom != null &&
                            originalRulingClan != null &&
                            kingdom.RulingClan != originalRulingClan)
                        {
                            ChangeRulingClanAction.Apply(
                                kingdom,
                                originalRulingClan);
                        }
                    }
                    catch
                    {
                    }
                }

                Notify(T(
                    "SSP_SLAVE_RECRUIT_FAILED",
                    "The lord could not be persuaded to enter your service."));
            }
            finally
            {
                EndSlaveLeaderPersuasion();
            }
        }
        private bool CanToggleSlaveFreedomPurchases(MenuCallbackArgs args)
        {
            args.optionLeaveType = GameMenuOption.LeaveType.Manage;

            if (GetCurrentOwnedSettlement() == null)
                return false;

            SetSlaveFreedomToggleText();
            return true;
        }

        private void EndSlaveLeaderConversation()
        {
            EndSlaveLeaderPersuasion();
            _activeSlaveLeaderId = null;
        }

        private void EndSlaveLeaderPersuasion()
        {
            if (Campaign.Current != null &&
                Campaign.Current.ConversationManager != null)
            {
                Campaign.Current.ConversationManager.ConversationEndOneShot -=
                    EndSlaveLeaderPersuasion;
            }

            if (ConversationManager.GetPersuasionIsActive())
                ConversationManager.EndPersuasion();

            _slavePersuasionRunning = false;
            _slavePersuasionHeroId = null;
            _slavePersuasionOptions = null;
            _slavePersuasionStage = 0;

            ActiveSlavePersuasionOptions.Clear();
            ActiveSlavePersuasionChances.Clear();
        }

        private SlaveRecord FindWorkingLeaderRecord(Hero hero)
        {
            if (hero == null || string.IsNullOrEmpty(hero.StringId))
                return null;

            return _slaves.FirstOrDefault(s =>
                s != null &&
                s.IsHero &&
                s.Status == SlaveRecord.WorkingStatus &&
                s.HeroId == hero.StringId);
        }

        private bool IsPersuadableLeaderRecord(SlaveRecord record)
        {
            if (record == null ||
                !record.IsHero ||
                string.IsNullOrEmpty(record.HeroId) ||
                record.Status != SlaveRecord.WorkingStatus)
            {
                return false;
            }

            Hero hero = Hero.FindFirst(
                h => h != null && h.StringId == record.HeroId);

            return hero != null && hero.IsAlive;
        }
        private static bool HasPlayerFacingMarketName(
    CharacterObject character)
        {
            if (character == null || character.Name == null)
                return false;

            string displayName = character.Name.ToString();

            if (string.IsNullOrWhiteSpace(displayName))
                return false;

            displayName = displayName.Trim();

            string characterId = character.StringId ?? string.Empty;

            // الاسم الذي يساوي معرّف الشخصية يعني غالبًا أن التوطين/الاسم غير موجود.
            if (!string.IsNullOrWhiteSpace(characterId) &&
                string.Equals(
                    displayName,
                    characterId.Trim(),
                    StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            // لا نعرض قوالب معدات المعركة أو قوالب البطولة في السوق.
            if (!string.IsNullOrEmpty(characterId) &&
                (characterId.IndexOf(
                     "tournament_template_",
                     StringComparison.OrdinalIgnoreCase) >= 0 ||
                 characterId.IndexOf(
                     "battle_equipment",
                     StringComparison.OrdinalIgnoreCase) >= 0))
            {
                return false;
            }

            // أمثلة مثل empire_battle_equipment_normal تُعامل كمعرّف داخلي،
            // وليس كاسم صالح للعرض.
            bool looksLikeRawIdentifier =
                displayName.IndexOf('_') >= 0 &&
                displayName.All(characterNameCharacter =>
                    char.IsLetterOrDigit(characterNameCharacter) ||
                    characterNameCharacter == '_' ||
                    characterNameCharacter == '-' ||
                    characterNameCharacter == '.');

            return !looksLikeRawIdentifier;
        }

        private static int TransferSlaveMountsToPlayer(
            CharacterObject character,
            int confirmedSlaveCount,
            ItemRoster sourceItems)
        {
            // لم نعد ننقل الحصان من المخزون؛ نغيّر نوع العبد بدلًا من ذلك.
            return 0;
        }
        private static bool IsRegularWorkerRecord(SlaveRecord record)
        {
            if (record == null || record.IsHero)
                return false;

            CharacterObject character =
                CharacterObject.Find(record.SourceTroopId);

            return character != null && !character.IsHero;
        }

        private void ImproveConditions(MenuCallbackArgs args)
        {
            Settlement settlement = GetCurrentOwnedSettlement();
            if (settlement == null || Hero.MainHero == null)
                return;

            List<SlaveRecord> workers =
                GetWorkers(settlement.StringId);

            if (workers.Count == 0)
                return;

            int today = GetCurrentCampaignDay();
            int lastDay;

            if (_lastConditionsDayBySettlement.TryGetValue(
                    settlement.StringId,
                    out lastDay) &&
                today - lastDay < ConditionsCooldownDays)
            {
                return;
            }

            int cost = GetConditionsCost(workers.Count);
            if (Hero.MainHero.Gold < cost)
                return;

            GiveGoldAction.ApplyBetweenCharacters(
                Hero.MainHero,
                null,
                cost,
                true);

            foreach (SlaveRecord slave in workers)
            {
                slave.Spirit = ClampStat(slave.Spirit + 10);
                slave.Fear = ClampStat(slave.Fear - 10);
                slave.Loyalty = ClampStat(slave.Loyalty + 8);
            }

            _lastConditionsDayBySettlement[settlement.StringId] = today;

            GameMenu.SwitchToMenu("ssp_yard");
            ShowYardWindow(settlement);
        }

        private int GetConditionsCost(int workerCount)
        {
            return Math.Min(
                ConditionsCostCap,
                ConditionsCostBase +
                Math.Max(0, workerCount) * ConditionsCostPerSlave);
        }

        private static int GetCurrentCampaignDay()
        {
            return (int)Math.Floor(CampaignTime.Now.ToDays);
        }

        private void OpenTransferScreen(
            Settlement settlement,
            TroopRoster leftMemberRoster,
            TroopRoster rightMemberRoster,
            TransferMode mode,
            bool heroesOnly,
            string leftTitle,
            string rightTitle,
            string transferPartyId = null,
            bool sellPlayerTroops = false)
        {
            SlaveModLog.Enter("SlaveSystemCampaignBehavior.OpenTransferScreen mode=" + mode);
            SlaveModLog.Checkpoint("OpenTransferScreen", "before filtering dummy rosters");
            int omittedLeftHeroes;
            int omittedRightHeroes;

            bool keepYardTransportHeroes =
                mode == TransferMode.TransportYardSlaves;

            leftMemberRoster = CreatePartyScreenRoster(
                leftMemberRoster,
                out omittedLeftHeroes,
                keepYardTransportHeroes);

            rightMemberRoster = CreatePartyScreenRoster(
                rightMemberRoster,
                out omittedRightHeroes,
                keepYardTransportHeroes);

            int omittedHeroCount =
                omittedLeftHeroes + omittedRightHeroes;

            if (omittedHeroCount > 0)
            {
                TextObject message = T(
                    "SSP_PARTY_SCREEN_HERO_FILTERED",
                    "{COUNT} hero(es) were left out of this troop transfer screen. They remain where they are.");

                message.SetTextVariable("COUNT", omittedHeroCount);
                Notify(message);
            }

            if (leftMemberRoster.TotalManCount <= 0)
                return;
            _transferSnapshot = leftMemberRoster.CloneRosterData();
            _transferSettlementId =
                settlement != null ? settlement.StringId : null;
            _transferPartyId = transferPartyId;
            _transferMode = mode;
            _transferHeroesOnly = heroesOnly;

            _npcSaleFromPartyTroops =
                mode == TransferMode.SellNpcPrisoners &&
                sellPlayerTroops;

            bool npcPurchaseMode =
                IsNpcCaptivePurchaseMode(mode);

            // هامش شراء ثابت خلال اليوم بدل تغييره عشوائيًا عند فتح الشاشة.
            _npcMarketMarkupPercent = npcPurchaseMode
                ? GetDailyNpcMarketMarkupPercent()
                : 25;

            if (npcPurchaseMode ||
                mode == TransferMode.SellYardSlaves ||
                mode == TransferMode.SellNpcPrisoners)
            {
                SlaveMarketPriceContext.Activate(GetMarketPrice);
            }
            else
            {
                SlaveMarketPriceContext.Deactivate();
            }

            SlaveModLog.Checkpoint(
                "OpenTransferScreen",
                "before OpenScreenWithDummyRoster; left=" + leftMemberRoster.TotalManCount +
                ", right=" + rightMemberRoster.TotalManCount +
                ", mode=" + mode + ", settlement=" +
                (settlement == null ? "<null>" : settlement.StringId));
            Helpers.PartyScreenHelper.OpenScreenWithDummyRoster(
                leftMemberRoster,
                TroopRoster.CreateDummyTroopRoster(),
                rightMemberRoster,
                TroopRoster.CreateDummyTroopRoster(),
                new TextObject(leftTitle),
                new TextObject(rightTitle),
                10000,
                10000,
                CanFinishTransfer,
                OnTransferScreenClosed,
                IsTroopTransferable);
            SlaveModLog.Checkpoint("OpenTransferScreen", "OpenScreenWithDummyRoster returned normally");
        }
        private static bool IsNpcCaptivePurchaseMode(TransferMode mode)
        {
            return mode == TransferMode.BuyNpcCaptives ||
                   mode == TransferMode.BuyNpcTraderCaptives;
        }
        private Tuple<bool, TextObject> CanFinishTransfer(
            TroopRoster leftMemberRoster,
            TroopRoster leftPrisonRoster,
            TroopRoster rightMemberRoster,
            TroopRoster rightPrisonRoster,
            int leftLimitNum,
            int rightLimitNum)
        {
            SlaveModLog.Enter("SlaveSystemCampaignBehavior.CanFinishTransfer mode=" + _transferMode);
            Dictionary<CharacterObject, int> selected = null;

            if (_transferSnapshot != null &&
                leftMemberRoster != null)
            {
                selected = GetMovedCounts(
                    _transferSnapshot,
                    leftMemberRoster);
            }

            bool mountedRestrictionMode =
                _transferMode == TransferMode.SellYardSlaves ||
                _transferMode == TransferMode.BuyNpcCaptives ||
                _transferMode == TransferMode.BuyNpcTraderCaptives;

            if (mountedRestrictionMode &&
                ContainsMountedRegularTroop(selected))
            {
                return new Tuple<bool, TextObject>(
                    false,
                    MountedTroopRestrictionText());
            }

            if (_transferMode == TransferMode.SellNpcPrisoners &&
                selected != null)
            {
                bool invalidSaleSelection = selected.Any(entry =>
                {
                    if (entry.Value <= 0 || entry.Key == null)
                        return false;

                    if (_npcSaleFromPartyTroops)
                        return !IsEligiblePlayerSoldier(entry.Key);

                    if (entry.Key.IsHero)
                        return entry.Key.HeroObject == null;

                    return !IsEligiblePlayerSoldier(entry.Key);
                });

                if (invalidSaleSelection)
                {
                    return new Tuple<bool, TextObject>(
                        false,
                        T(
                            "SSP_NPC_SELL_INVALID_SELECTION",
                            "One or more selected characters are no longer eligible for this sale."));
                }
            }

            if (_transferMode == TransferMode.BuyNpcCaptives &&
                selected != null &&
                selected.Keys.Any(character =>
                    !HasDisplayableNpcMarketName(character)))
            {
                return new Tuple<bool, TextObject>(
                    false,
                    T(
                        "SSP_NPC_MARKET_INVALID_CHARACTER",
                        "This captive is not available in the local market."));
            }

            if (IsNpcCaptivePurchaseMode(_transferMode) &&
                selected != null)
            {
                int price = GetNpcMarketTotalPrice(selected);

                if (price > 0 &&
                    (Hero.MainHero == null ||
                     Hero.MainHero.Gold < price))
                {
                    TextObject message = T(
                        "SSP_NOT_ENOUGH_GOLD",
                        "Not enough denars. Required: {PRICE}");
                    message.SetTextVariable("PRICE", price);

                    return new Tuple<bool, TextObject>(
                        false,
                        message);
                }
            }

            if (_transferMode == TransferMode.EnslaveRegulars &&
                selected != null)
            {
                int requested = selected.Values.Sum();
                if (requested > GetYardCapacityRemaining(
                        Settlement.Find(_transferSettlementId)))
                {
                    int remaining = GetYardCapacityRemaining(
                        Settlement.Find(_transferSettlementId));
                    TextObject capacityMessage = T(
                        "SSP_YARD_CAPACITY_LIMIT",
                        "This settlement's slave yard has room for {REMAINING} more worker(s) (capacity {CAPACITY}). The selected amount was {REQUESTED}.");
                    capacityMessage.SetTextVariable("REMAINING", remaining);
                    capacityMessage.SetTextVariable(
                        "CAPACITY",
                        GetYardCapacity(Settlement.Find(_transferSettlementId)));
                    capacityMessage.SetTextVariable("REQUESTED", requested);
                    return new Tuple<bool, TextObject>(false, capacityMessage);
                }
            }

            return new Tuple<bool, TextObject>(
                true,
                new TextObject(string.Empty));
        }
        private bool IsTroopTransferable(
            CharacterObject character,
            PartyScreenLogic.TroopType type,
            PartyScreenLogic.PartyRosterSide side,
            PartyBase leftOwnerParty)
        {
            if (character == null ||
                side != PartyScreenLogic.PartyRosterSide.Left ||
                type != PartyScreenLogic.TroopType.Member)
            {
                return false;
            }

            if (_transferMode == TransferMode.TransportYardSlaves)
                return true;

            if (_transferMode == TransferMode.BuyNpcCaptives ||
                _transferMode == TransferMode.BuyNpcTraderCaptives)
            {
                return IsNpcMarketRestockCandidate(character);
            }

            if (_transferMode == TransferMode.SellNpcPrisoners)
            {
                if (_npcSaleFromPartyTroops)
                    return IsEligiblePlayerSoldier(character);

                return character.IsHero
                    ? character.HeroObject != null
                    : IsEligiblePlayerSoldier(character);
            }

            if (_transferMode == TransferMode.SellYardSlaves)
                return !IsMountedRegularTroop(character);

            if (_transferMode == TransferMode.EnslaveRegulars)
                return IsEligiblePlayerSoldier(character);

            if (_transferMode == TransferMode.EnslaveLords)
                return character.IsHero;

            if (_transferMode == TransferMode.WithdrawWorkers ||
                _transferMode == TransferMode.WithdrawWorkersToPrisoners)
            {
                return !character.IsHero;
            }

            return _transferHeroesOnly
                ? character.IsHero
                : !character.IsHero;
        }
        private sealed class TransportFormationOption
        {
            public string NameId;
            public string FallbackName;
            public CharacterObject GuardTroop;
            public int GuardCount;
            public int TotalFee;
        }
        private List<TransportFormationOption> BuildTransportFormations(
            CultureObject culture)
        {
            List<TransportFormationOption> result =
                new List<TransportFormationOption>();

            if (culture == null)
                return result;

            CharacterObject[] candidates =
            {
        culture.BasicTroop,
        culture.CaravanGuard,
        culture.EliteBasicTroop
    };

            List<CharacterObject> guards =
                new List<CharacterObject>();

            foreach (CharacterObject candidate in candidates)
            {
                if (candidate == null || candidate.IsHero)
                    continue;

                if (!guards.Any(existing =>
                        existing.StringId == candidate.StringId))
                {
                    guards.Add(candidate);
                }
            }

            guards = guards
                .OrderBy(guard => guard.Tier)
                .ThenBy(guard => guard.StringId)
                .ToList();

            if (guards.Count == 0)
                return result;

            CharacterObject lightGuard = guards[0];
            CharacterObject standardGuard = guards[guards.Count / 2];
            CharacterObject heavyGuard = guards[guards.Count - 1];

            result.Add(new TransportFormationOption
            {
                NameId = "SSP_TRANSPORT_FORMATION_LIGHT",
                FallbackName = "Light Escort",
                GuardTroop = lightGuard,
                GuardCount = 20
            });

            result.Add(new TransportFormationOption
            {
                NameId = "SSP_TRANSPORT_FORMATION_STANDARD",
                FallbackName = "Armed Escort",
                GuardTroop = standardGuard,
                GuardCount = 40
            });

            result.Add(new TransportFormationOption
            {
                NameId = "SSP_TRANSPORT_FORMATION_HEAVY",
                FallbackName = "Heavy Escort",
                GuardTroop = heavyGuard,
                GuardCount = 60
            });

            return result;
        }

        private bool TryCalculateFormationTransportFee(
            IDictionary<CharacterObject, int> cargo,
            TransportFormationOption formation,
            out int fee)
        {
            fee = 0;

            if (formation == null ||
                formation.GuardTroop == null ||
                formation.GuardCount <= 0)
            {
                return false;
            }

            int cargoFee;

            if (!TryCalculateNpcTransportFee(cargo, out cargoFee))
                return false;

            int chargedTier = Math.Max(
                1,
                Math.Min(4, formation.GuardTroop.Tier));

            int guardSurcharge;

            if (!TryGetTransportTierSurcharge(
                    chargedTier,
                    out guardSurcharge))
            {
                return false;
            }

            long total =
                (long)cargoFee +
                (long)guardSurcharge * formation.GuardCount;

            fee = (int)Math.Min(total, (long)int.MaxValue);
            formation.TotalFee = fee;

            return true;
        }

        private void ShowTransportFormationSelection(
            Settlement source,
            Settlement destination,
            Dictionary<CharacterObject, int> cargo,
            Action<TransportFormationOption> onSelected)
        {
            if (source == null ||
                destination == null ||
                cargo == null ||
                cargo.Count == 0 ||
                onSelected == null)
            {
                return;
            }

            List<TransportFormationOption> formations =
                BuildTransportFormations(source.Culture);

            if (formations.Count == 0)
            {
                Notify(T(
                    "SSP_TRANSPORT_NO_FORMATIONS",
                    "No suitable escort formations are available."));
                return;
            }

            List<InquiryElement> elements =
                new List<InquiryElement>();

            foreach (TransportFormationOption formation in formations)
            {
                int fee;

                if (!TryCalculateFormationTransportFee(
                        cargo,
                        formation,
                        out fee))
                {
                    continue;
                }

                int chargedTier = Math.Max(
                    1,
                    Math.Min(4, formation.GuardTroop.Tier));

                TextObject formationName =
                    T(formation.NameId, formation.FallbackName);

                TextObject row = T(
                    "SSP_TRANSPORT_FORMATION_LINE",
                    "{FORMATION} — {COUNT} x {GUARD} (Tier {TIER}) — transport: {PRICE} denars");

                row.SetTextVariable(
                    "FORMATION",
                    formationName.ToString());

                row.SetTextVariable(
                    "COUNT",
                    formation.GuardCount);

                row.SetTextVariable(
                    "GUARD",
                    formation.GuardTroop.Name.ToString());

                row.SetTextVariable(
                    "TIER",
                    chargedTier);

                row.SetTextVariable(
                    "PRICE",
                    fee);

                elements.Add(new InquiryElement(
                    formation,
                    row.ToString(),
                    null,
                    true,
                    string.Empty));
            }

            if (elements.Count == 0)
            {
                Notify(T(
                    "SSP_TRANSPORT_NO_FORMATIONS",
                    "No suitable escort formations are available."));
                return;
            }

            MBInformationManager.ShowMultiSelectionInquiry(
                new MultiSelectionInquiryData(
                    L(
                        "SSP_TRANSPORT_FORMATION_TITLE",
                        "Choose a carrier escort"),
                    L(
                        "SSP_TRANSPORT_FORMATION_TEXT",
                        "Choose the strength of the escort and review its transport price."),
                    elements,
                    true,
                    1,
                    1,
                    L("SSP_SELECT", "Select"),
                    L("SSP_CANCEL", "Cancel"),
                    selection =>
                    {
                        TransportFormationOption chosen =
                            selection == null || selection.Count == 0
                                ? null
                                : selection[0].Identifier
                                    as TransportFormationOption;

                        if (chosen != null)
                            onSelected(chosen);
                    },
                    selection => { },
                    string.Empty),
                true);
        }
        private readonly HashSet<string> _pendingTransportArrivalPartyIds =
    new HashSet<string>(StringComparer.Ordinal);
        private bool AddTransportFormationAndFood(
            MobileParty carrier,
            TransportFormationOption formation)
        {
            if (carrier == null ||
                carrier.Party == null ||
                formation == null ||
                formation.GuardTroop == null ||
                formation.GuardCount <= 0 ||
                DefaultItems.Grain == null)
            {
                return false;
            }

            carrier.Party.MemberRoster.AddToCounts(
                formation.GuardTroop,
                formation.GuardCount);

            int people = Math.Max(
                1,
                carrier.Party.MemberRoster.TotalManCount +
                carrier.Party.PrisonRoster.TotalManCount);

            // حصتان لكل شخص، مع حد أعلى لتجنب تحميل الناقل بكمية ضخمة.
            int foodCount = Math.Min(
                160,
                Math.Max(20, people * 2));

            carrier.Party.ItemRoster.AddToCounts(
                DefaultItems.Grain,
                foodCount);


            return true;
        }
        private void OnTransferScreenClosed(
            PartyBase leftOwnerParty,
            TroopRoster leftMemberRoster,
            TroopRoster leftPrisonRoster,
            PartyBase rightOwnerParty,
            TroopRoster rightMemberRoster,
            TroopRoster rightPrisonRoster,
            bool fromCancel)
        {
            string transferPartyId = _transferPartyId;
            TroopRoster snapshot = _transferSnapshot;
            string settlementId = _transferSettlementId;
            TransferMode mode = _transferMode;
            SlaveModLog.Enter("SlaveSystemCampaignBehavior.OnTransferScreenClosed mode=" + mode + " cancelled=" + fromCancel);

            SlaveMarketPriceContext.Deactivate();

            _transferSnapshot = null;
            _transferSettlementId = null;
            _transferPartyId = null;

            if (fromCancel ||
                snapshot == null ||
                leftMemberRoster == null)
            {
                return;
            }

            Dictionary<CharacterObject, int> movedCounts =
                GetMovedCounts(snapshot, leftMemberRoster);

            if (movedCounts.Count == 0)
                return;

            if (mode == TransferMode.BuyNpcTraderCaptives)
            {
                MobileParty trader = MobileParty.All.FirstOrDefault(
                    party =>
                        party != null &&
                        party.StringId == transferPartyId);

                CompleteAutonomousTraderPurchase(
                    trader,
                    movedCounts);
                return;
            }

            if (mode == TransferMode.TransportYardSlaves)
            {
                SlaveModLog.Checkpoint(
                    "OnTransferScreenClosed",
                    "yard transfer selected count=" + movedCounts.Values.Sum() +
                    ", source=" + (settlementId ?? "<null>") +
                    "; resolving source settlement");
                Settlement source = Settlement.Find(settlementId);

                if (source == null ||
                    Clan.PlayerClan == null ||
                    source.OwnerClan != Clan.PlayerClan)
                {
                    Notify(T(
                        "SSP_SETTLEMENT_LOST",
                        "The settlement is no longer owned by your clan."));
                    return;
                }

                SlaveModLog.Checkpoint(
                    "OnTransferScreenClosed",
                    "opening yard destination inquiry");
                ShowYardSlaveTransportDestinationSelection(
                    source,
                    movedCounts);
                SlaveModLog.Checkpoint(
                    "OnTransferScreenClosed",
                    "yard destination inquiry returned");
                return;
            }

            if (mode == TransferMode.SellNpcPrisoners)
            {
                Settlement seller = Settlement.Find(settlementId);

                if (!IsMarketSettlement(seller) ||
                    seller.Party == null)
                {
                    Notify(T(
                        "SSP_NPC_MARKET_STOCK_CHANGED",
                        "The local market is no longer available."));
                    return;
                }

                CompleteNpcPrisonerSale(
                    seller,
                    movedCounts);
                return;
            }

            if (mode == TransferMode.BuyNpcCaptives)
            {
                Settlement seller = Settlement.Find(settlementId);

                if (!IsMarketSettlement(seller))
                {
                    Notify(T(
                        "SSP_NPC_MARKET_STOCK_CHANGED",
                        "The selected captives are no longer available."));
                    return;
                }

                CompleteNpcMarketPurchase(
                    seller,
                    movedCounts);
                return;
            }

            Settlement settlement = Settlement.Find(settlementId);

            if (settlement == null ||
                Clan.PlayerClan == null ||
                settlement.OwnerClan != Clan.PlayerClan)
            {
                Notify(T(
                    "SSP_SETTLEMENT_LOST",
                    "The settlement is no longer owned by your clan."));
                return;
            }

            if (mode == TransferMode.SellYardSlaves)
            {
                CompleteYardSlaveSale(
                    settlement,
                    movedCounts);
                return;
            }

            if (mode == TransferMode.WithdrawWorkers)
            {
                WithdrawSelectedWorkers(
                    settlement,
                    movedCounts);
                return;
            }

            if (mode == TransferMode.WithdrawWorkersToPrisoners)
            {
                WithdrawSelectedWorkersToPrisoners(
                    settlement,
                    movedCounts);
                return;
            }

            EnslaveSelectedPrisoners(
                settlement,
                movedCounts);
        }
        private const string SlaveFreedomPurchasesSaveKey =
    "SlaveSystemPlus_AutoFreedomPurchases_V1";
        private void CompleteNpcPrisonerSale(
    Settlement seller,
    Dictionary<CharacterObject, int> selected)
        {
            bool sellPartyTroops = _npcSaleFromPartyTroops;
            _npcSaleFromPartyTroops = false;

            if (sellPartyTroops)
            {
                CompleteNpcPartyTroopSale(seller, selected);
                return;
            }

            if (!IsMarketSettlement(seller) ||
                seller.Party == null ||
                seller.Culture == null ||
                Hero.MainHero == null ||
                MobileParty.MainParty == null ||
                MobileParty.MainParty.Party == null ||
                MobileParty.MainParty.PrisonRoster == null ||
                selected == null)
            {
                return;
            }

            Dictionary<CharacterObject, int> picks = selected
                .Where(entry =>
                    entry.Key != null &&
                    entry.Value > 0)
                .ToDictionary(
                    entry => entry.Key,
                    entry => entry.Value);

            if (picks.Count == 0)
                return;

            TroopRoster playerPrisoners =
                MobileParty.MainParty.PrisonRoster;

            Dictionary<CharacterObject, int> heroPicks =
                new Dictionary<CharacterObject, int>();

            Dictionary<CharacterObject, int> regularPicks =
                new Dictionary<CharacterObject, int>();

            bool invalidPick = false;

            foreach (KeyValuePair<CharacterObject, int> entry in picks)
            {
                if (entry.Key.IsHero)
                {
                    if (entry.Key.HeroObject == null ||
                        entry.Value != 1)
                    {
                        invalidPick = true;
                        break;
                    }

                    heroPicks.Add(entry.Key, entry.Value);
                }
                else
                {
                    if (!IsEligiblePlayerSoldier(entry.Key))
                    {
                        invalidPick = true;
                        break;
                    }

                    regularPicks.Add(entry.Key, entry.Value);
                }

                if (playerPrisoners.GetTroopCount(entry.Key) < entry.Value)
                {
                    invalidPick = true;
                    break;
                }
            }

            if (invalidPick)
            {
                Notify(T(
                    "SSP_NPC_SELL_STOCK_CHANGED",
                    "Some selected prisoners are no longer available."));
                return;
            }

            CharacterObject marketSlave = null;

            if (regularPicks.Count > 0)
            {
                marketSlave = GetMarketSlaveTroop(seller.Culture);

                if (marketSlave == null)
                {
                    Notify(T(
                        "SSP_SLAVE_CULTURE_TROOP_MISSING",
                        "The slave unit for this settlement's culture is not registered."));
                    return;
                }
            }

            int salePrice =
                GetNpcSaleTotalPrice(picks, seller.Culture);

            if (salePrice <= 0)
                return;

            Dictionary<CharacterObject, int> heroStockBefore =
                new Dictionary<CharacterObject, int>();

            foreach (CharacterObject heroCharacter in heroPicks.Keys)
            {
                heroStockBefore[heroCharacter] =
                    seller.Party.PrisonRoster.GetTroopCount(heroCharacter);
            }

            int expectedHeroCount = heroPicks.Values.Sum();

            if (expectedHeroCount > 0)
            {
                int movedHeroCount = MoveSelectedNpcPrisoners(
                    playerPrisoners,
                    seller.Party,
                    heroPicks,
                    true);

                if (movedHeroCount != expectedHeroCount)
                {
                    RollbackNpcSaleHeroes(
                        seller,
                        MobileParty.MainParty.Party,
                        heroStockBefore);

                    Notify(T(
                        "SSP_NPC_SELL_STOCK_CHANGED",
                        "The sale could not be completed because prisoner stock changed."));
                    return;
                }
            }

            List<KeyValuePair<CharacterObject, int>> removedRegulars =
                new List<KeyValuePair<CharacterObject, int>>();

            foreach (KeyValuePair<CharacterObject, int> entry in regularPicks)
            {
                int removedNow = RemoveFromRoster(
                    playerPrisoners,
                    entry.Key,
                    entry.Value);

                if (removedNow != entry.Value)
                {
                    if (removedNow > 0)
                    {
                        playerPrisoners.AddToCounts(
                            entry.Key,
                            removedNow);
                    }

                    foreach (KeyValuePair<CharacterObject, int> previous
                             in removedRegulars)
                    {
                        playerPrisoners.AddToCounts(
                            previous.Key,
                            previous.Value);
                    }

                    RollbackNpcSaleHeroes(
                        seller,
                        MobileParty.MainParty.Party,
                        heroStockBefore);

                    Notify(T(
                        "SSP_NPC_SELL_STOCK_CHANGED",
                        "The sale could not be completed because prisoner stock changed."));
                    return;
                }

                removedRegulars.Add(entry);
            }

            int regularCount = regularPicks.Values.Sum();

            if (regularCount > 0)
            {
                seller.Party.PrisonRoster.AddToCounts(
                    marketSlave,
                    regularCount);
            }

            int expectedCount = picks.Values.Sum();

            GiveGoldAction.ApplyBetweenCharacters(
                null,
                Hero.MainHero,
                salePrice,
                true);

            TextObject sold = T(
                "SSP_NPC_SELL_COMPLETE",
                "Sold {COUNT} prisoner(s) to the local market for {PRICE} denars.");

            sold.SetTextVariable("COUNT", expectedCount);
            sold.SetTextVariable("PRICE", salePrice);
            Notify(sold);
        }
        private static void RollbackNpcSaleHeroes(
    Settlement seller,
    PartyBase playerParty,
    IDictionary<CharacterObject, int> sellerStockBefore)
        {
            if (seller == null ||
                seller.Party == null ||
                playerParty == null ||
                sellerStockBefore == null)
            {
                return;
            }

            Dictionary<CharacterObject, int> rollback =
                new Dictionary<CharacterObject, int>();

            foreach (KeyValuePair<CharacterObject, int> entry
                     in sellerStockBefore)
            {
                if (entry.Key == null)
                    continue;

                int after =
                    seller.Party.PrisonRoster.GetTroopCount(entry.Key);

                int moved = Math.Max(
                    0,
                    Math.Min(1, after - entry.Value));

                if (moved > 0)
                    rollback[entry.Key] = moved;
            }

            if (rollback.Count > 0)
            {
                MoveSelectedNpcPrisoners(
                    seller.Party.PrisonRoster,
                    playerParty,
                    rollback,
                    true);
            }
        }
        private void CompleteNpcPartyTroopSale(
    Settlement seller,
    Dictionary<CharacterObject, int> selected)
        {
            if (!IsMarketSettlement(seller) ||
                seller.Party == null ||
                seller.Culture == null ||
                Hero.MainHero == null ||
                MobileParty.MainParty == null ||
                MobileParty.MainParty.MemberRoster == null ||
                selected == null)
            {
                return;
            }

            Dictionary<CharacterObject, int> picks = selected
                .Where(entry =>
                    entry.Key != null &&
                    entry.Value > 0)
                .ToDictionary(
                    entry => entry.Key,
                    entry => entry.Value);

            if (picks.Count == 0)
                return;

            if (picks.Keys.Any(character =>
                    !IsEligiblePlayerSoldier(character)))
            {
                Notify(T(
                    "SSP_NPC_SELL_INVALID_SELECTION",
                    "One or more selected characters are no longer eligible for this sale."));
                return;
            }

            CharacterObject marketSlave =
                GetMarketSlaveTroop(seller.Culture);

            if (marketSlave == null)
            {
                Notify(T(
                    "SSP_SLAVE_CULTURE_TROOP_MISSING",
                    "The slave unit for this settlement's culture is not registered."));
                return;
            }

            TroopRoster memberRoster =
                MobileParty.MainParty.MemberRoster;

            foreach (KeyValuePair<CharacterObject, int> entry in picks)
            {
                if (memberRoster.GetTroopCount(entry.Key) < entry.Value)
                {
                    Notify(T(
                        "SSP_NPC_TROOP_SELL_STOCK_CHANGED",
                        "Some selected troops are no longer in your party."));
                    return;
                }
            }

            int salePrice =
                GetNpcSaleTotalPrice(picks, seller.Culture);

            if (salePrice <= 0)
                return;

            List<KeyValuePair<CharacterObject, int>> removedTroops =
                new List<KeyValuePair<CharacterObject, int>>();

            foreach (KeyValuePair<CharacterObject, int> entry in picks)
            {
                int removedNow = RemoveFromRoster(
                    memberRoster,
                    entry.Key,
                    entry.Value);

                if (removedNow != entry.Value)
                {
                    if (removedNow > 0)
                    {
                        memberRoster.AddToCounts(
                            entry.Key,
                            removedNow);
                    }

                    foreach (KeyValuePair<CharacterObject, int> previous
                             in removedTroops)
                    {
                        memberRoster.AddToCounts(
                            previous.Key,
                            previous.Value);
                    }

                    Notify(T(
                        "SSP_NPC_TROOP_SELL_STOCK_CHANGED",
                        "The sale could not be completed because party troop stock changed."));
                    return;
                }

                removedTroops.Add(entry);
            }

            int soldCount = picks.Values.Sum();

            seller.Party.PrisonRoster.AddToCounts(
                marketSlave,
                soldCount);

            GiveGoldAction.ApplyBetweenCharacters(
                null,
                Hero.MainHero,
                salePrice,
                true);

            TextObject sold = T(
                "SSP_NPC_TROOP_SELL_COMPLETE",
                "Sold {COUNT} troop(s) to the local market for {PRICE} denars.");

            sold.SetTextVariable("COUNT", soldCount);
            sold.SetTextVariable("PRICE", salePrice);
            Notify(sold);
        }

        internal const float MaxSkillPersuasionChance = 0.65f;

        // القيمة الافتراضية false: الشراء التلقائي ممنوع.
        private bool _allowSlaveFreedomPurchases;
        private void ShowYardSlaveTransportDestinationSelection(
            Settlement source,
            Dictionary<CharacterObject, int> selected)
        {
            SlaveModLog.Enter(
                "SlaveSystemCampaignBehavior.ShowYardSlaveTransportDestinationSelection");
            if (source == null ||
                selected == null ||
                selected.Count == 0 ||
                Clan.PlayerClan == null)
            {
                SlaveModLog.Checkpoint(
                    "ShowYardSlaveTransportDestinationSelection",
                    "aborted: invalid source, cargo, or player clan");
                return;
            }

            SlaveModLog.Checkpoint(
                "ShowYardSlaveTransportDestinationSelection",
                "source=" + source.StringId +
                ", selected=" + selected.Values.Sum());
            List<Settlement> destinations = Settlement.All
                .Where(settlement =>
                    settlement != null &&
                    settlement.StringId != source.StringId &&
                    settlement.OwnerClan == Clan.PlayerClan &&
                    IsMarketSettlement(settlement) &&
                    selected.Values.Sum() <=
                        GetYardCapacityRemaining(settlement))
                .OrderBy(settlement => settlement.Name.ToString())
                .ToList();

            SlaveModLog.Checkpoint(
                "ShowYardSlaveTransportDestinationSelection",
                "eligible destinations=" + destinations.Count);

            if (destinations.Count == 0)
            {
                int requested = selected.Values.Sum();
                TextObject explanation = T(
                    "SSP_YARD_TRANSPORT_NO_SPACE",
                    "No other owned settlement has enough free slave-yard space for {REQUESTED} slaves. Capacity depends on yard size and current occupants.");
                explanation.SetTextVariable("REQUESTED", requested);
                InformationManager.ShowInquiry(new InquiryData(
                    L("SSP_YARD_TRANSPORT_DESTINATION_TITLE", "Choose a destination"),
                    explanation.ToString(), true, false,
                    L("SSP_OK", "OK"), string.Empty, null, null));
                return;
            }

            List<InquiryElement> elements = destinations
                .Select(settlement =>
                {
                    TextObject label = T(
                        "SSP_DESTINATION_SETTLEMENT_LABEL",
                        "{SETTLEMENT} ({TYPE})");

                    label.SetTextVariable("SETTLEMENT", settlement.Name);
                    label.SetTextVariable(
                        "TYPE",
                        GetSettlementTypeLabel(settlement));
                    label = new TextObject(
                        label.ToString() + " - " +
                        GetYardOccupancy(settlement) + "/" +
                        GetYardCapacity(settlement) + " (" +
                        GetYardCapacityRemaining(settlement) + " free)");

                    return new InquiryElement(
                        settlement,
                        label.ToString(),
                        null,
                        true,
                        string.Empty);
                })
                .ToList();

            SlaveModLog.Checkpoint(
                "ShowYardSlaveTransportDestinationSelection",
                "opening inquiry with " + elements.Count + " destinations");
            MBInformationManager.ShowMultiSelectionInquiry(
                new MultiSelectionInquiryData(
                    L(
                        "SSP_YARD_TRANSPORT_DESTINATION_TITLE",
                        "Choose a destination"),
                    L(
                        "SSP_YARD_TRANSPORT_DESTINATION_TEXT",
                        "Choose one settlement you own."),
                    elements,
                    true,
                    1,
                    1,
                    L("SSP_SELECT", "Select"),
                    L("SSP_CANCEL", "Cancel"),
                    selection =>
                    {
                        SlaveModLog.Checkpoint(
                            "ShowYardSlaveTransportDestinationSelection",
                            "destination selected; count=" +
                            (selection == null ? 0 : selection.Count));
                        Settlement destination = selection == null
                            ? null
                            : selection
                                .Select(element =>
                                    element.Identifier as Settlement)
                                .FirstOrDefault(settlement =>
                                    settlement != null);

                        if (destination == null)
                            return;

                        Dictionary<CharacterObject, int> cargo = selected
                            .Where(entry =>
                                entry.Key != null &&
                                entry.Value > 0)
                            .ToDictionary(
                                entry => entry.Key,
                                entry => entry.Value);

                        if (cargo.Count == 0)
                            return;

                        ShowTransportFormationSelection(
                            source,
                            destination,
                            cargo,
                            formation =>
                            {
                                int fee;

                                if (!TryCalculateFormationTransportFee(
                                        cargo,
                                        formation,
                                        out fee))
                                {
                                    Notify(T(
                                        "SSP_TRANSPORT_TIER_NOT_SET",
                                        "A transport fee has not been defined for this cargo or escort."));
                                    return;
                                }

                                if (Hero.MainHero == null ||
                                    Hero.MainHero.Gold < fee)
                                {
                                    TextObject notEnough = T(
                                        "SSP_TRANSPORT_NOT_ENOUGH_GOLD",
                                        "Not enough denars for transport. Required: {PRICE}.");

                                    notEnough.SetTextVariable("PRICE", fee);
                                    Notify(notEnough);
                                    return;
                                }

                                if (!StartYardSlaveTransport(
                                        source,
                                        destination,
                                        cargo,
                                        formation,
                                        fee))
                                {
                                    return;
                                }

                                GiveGoldAction.ApplyBetweenCharacters(
                                    Hero.MainHero,
                                    null,
                                    fee,
                                    true);
                            });
                    },
                    selection => { },
                    string.Empty),
                true);
        }
        private const string SlaveClothingItemId = "bandit_envelope_dress_v1";
        private bool StartYardSlaveTransport(
            Settlement source,
            Settlement destination,
            Dictionary<CharacterObject, int> selected,
            TransportFormationOption formation,
            int transportFee)
        {
            SlaveModLog.Enter(
                "SlaveSystemCampaignBehavior.StartYardSlaveTransport");
            SlaveModLog.Checkpoint(
                "StartYardSlaveTransport",
                "source=" + (source == null ? "<null>" : source.StringId) +
                ", destination=" +
                (destination == null ? "<null>" : destination.StringId) +
                ", cargo=" + (selected == null ? 0 : selected.Values.Sum()));
            if (source == null ||
                destination == null ||
                source.Party == null ||
                source.Culture == null ||
                Clan.PlayerClan == null ||
                source.OwnerClan != Clan.PlayerClan ||
                destination.OwnerClan != Clan.PlayerClan ||
                destination.StringId == source.StringId ||
                !IsMarketSettlement(destination) ||
                selected == null ||
                selected.Count == 0 ||
                formation == null ||
                formation.GuardTroop == null)
            {
                return false;
            }

            int selectedCount = selected.Values.Sum();
            if (selectedCount > GetYardCapacityRemaining(destination))
            {
                NotifyYardCapacity(destination, selectedCount);
                return false;
            }

            foreach (KeyValuePair<CharacterObject, int> entry in selected)
            {
                if (entry.Key == null ||
                    entry.Value <= 0 ||
                    (entry.Key.IsHero && entry.Value != 1))
                {
                    return false;
                }
            }

            int calculatedFee;

            if (!TryCalculateFormationTransportFee(
                    selected,
                    formation,
                    out calculatedFee) ||
                calculatedFee != transportFee)
            {
                Notify(T(
                    "SSP_TRANSPORT_PRICE_CHANGED",
                    "The transport price changed. Please choose the formation again."));
                return false;
            }

            List<SlaveRecord> recordsToMove =
                new List<SlaveRecord>();

            foreach (KeyValuePair<CharacterObject, int> entry in selected)
            {
                List<SlaveRecord> matching = _slaves
                    .Where(record =>
                        record != null &&
                        record.Status == SlaveRecord.WorkingStatus &&
                        record.SettlementId == source.StringId &&
                        record.SourceTroopId == entry.Key.StringId &&
                        !recordsToMove.Contains(record))
                    .Take(entry.Value)
                    .ToList();

                if (matching.Count != entry.Value)
                {
                    Notify(T(
                        "SSP_YARD_TRANSPORT_STOCK_CHANGED",
                        "Some selected slaves are no longer available in this yard."));
                    return false;
                }

                recordsToMove.AddRange(matching);
            }

            int expectedCount = selected.Values.Sum();
            CharacterObject captainTemplate = formation.GuardTroop;

            Hero captain = HeroCreator.CreateSpecialHero(
                captainTemplate,
                source,
                source.OwnerClan,
                source.OwnerClan,
                30);

            if (captain == null)
            {
                Notify(T(
                    "SSP_YARD_TRANSPORT_FAILED",
                    "A carrier could not be hired."));
                return false;
            }

            string carrierMountId;
            string carrierHarnessId;

            GetCarrierMapVisualIds(
                captainTemplate,
                out carrierMountId,
                out carrierHarnessId);

            MobileParty carrier = null;
            string transitMarker = null;

            try
            {
                carrier =
                    CustomPartyComponent.CreateCustomPartyWithTroopRoster(
                        source.GatePosition,
                        3f,
                        source,
                        T("SSP_YARD_TRANSPORT_PARTY", "Slave Carrier"),
                        source.OwnerClan,
                        TroopRoster.CreateDummyTroopRoster(),
                        TroopRoster.CreateDummyTroopRoster(),
                        captain,
                        carrierMountId,
                        carrierHarnessId,
                        0f,
                        false);

                if (carrier == null)
                {
                    throw new InvalidOperationException(
                        "The carrier party could not be created.");
                }

                if (captain.PartyBelongedTo != carrier)
                {
                    AddHeroToPartyAction.Apply(
                        captain,
                        carrier,
                        false);
                }

                carrier.PartyComponent.ChangePartyLeader(captain);

                foreach (KeyValuePair<CharacterObject, int> entry in selected)
                {
                    if (entry.Key.IsHero)
                    {
                        Hero slaveHero = entry.Key.HeroObject;

                        if (slaveHero == null || !slaveHero.IsAlive)
                        {
                            throw new InvalidOperationException(
                                "A selected hero is no longer available.");
                        }

                        int before =
                            carrier.PrisonRoster.GetTroopCount(entry.Key);

                        TakePrisonerSilently(
                            carrier.Party,
                            slaveHero);

                        int after =
                            carrier.PrisonRoster.GetTroopCount(entry.Key);

                        if (after - before < entry.Value)
                        {
                            throw new InvalidOperationException(
                                "The hero could not be placed in the carrier.");
                        }
                    }
                    else
                    {
                        carrier.PrisonRoster.AddToCounts(
                            entry.Key,
                            entry.Value);
                    }
                }

                if (!AddTransportFormationAndFood(carrier, formation))
                {
                    throw new InvalidOperationException(
                        "The escort or its food could not be added.");
                }

                transitMarker =
                    GetYardTransitMarker(carrier.StringId);

                foreach (SlaveRecord record in recordsToMove)
                    record.SettlementId = transitMarker;

                SetTransportPartyDestination(carrier, destination);

                _npcTransportOrders.Add(new NpcTransportOrder
                {
                    PartyId = carrier.StringId,
                    SellerSettlementId = source.StringId,
                    DestinationSettlementId = destination.StringId,
                    CaptainHeroId = captain.StringId,
                    Phase = NpcTransportPhase.Outbound,
                    PurchasePrice = 0,
                    TransportFee = transportFee,
                    TotalCaptives = expectedCount,
                    IsAutonomousTrader = false,
                    IsYardTransfer = true,
                    OriginKingdomId =
                        source.OwnerClan.Kingdom != null
                            ? source.OwnerClan.Kingdom.StringId
                            : string.Empty
                });

                if (Settlement.CurrentSettlement != null &&
                    Settlement.CurrentSettlement.StringId == source.StringId)
                {
                    GameMenu.SwitchToMenu("ssp_yard_workers");
                }

                return true;
            }
            catch (Exception exception)
            {
                SlaveModLog.Exception(
                    "StartYardSlaveTransport",
                    exception);
                if (carrier != null)
                {
                    RollbackYardTransportCargo(
                        source,
                        carrier,
                        selected);

                    RemoveTemporaryCarrierHero(
                        captain.StringId,
                        carrier.StringId);

                    using (CarrierTransferNotificationScope.Begin())
                    {
                        SlaveCarrierSpeedFloorPatch.Unregister(carrier);
                        DestroyPartyAction.Apply(null, carrier);
                    }
                }
                else
                {
                    RemoveTemporaryCarrierHero(
                        captain.StringId,
                        string.Empty);
                }

                if (!string.IsNullOrEmpty(transitMarker))
                {
                    foreach (SlaveRecord record in recordsToMove)
                    {
                        if (record.SettlementId == transitMarker)
                            record.SettlementId = source.StringId;
                    }
                }

                Notify(T(
                    "SSP_YARD_TRANSPORT_FAILED",
                    "A carrier could not be hired. The slaves remain in their yard."));
                return false;
            }
        }
        private void ShowNpcDestinationSelection(
    Settlement seller,
    Dictionary<CharacterObject, int> purchased)
        {
            if (seller == null ||
                purchased == null ||
                Clan.PlayerClan == null)
            {
                return;
            }

            List<Settlement> destinations = Settlement.All
                .Where(settlement =>
                    settlement != null &&
                    settlement.OwnerClan == Clan.PlayerClan &&
                    (settlement.IsTown ||
                     settlement.IsCastle ||
                     settlement.IsVillage))
                .OrderBy(settlement => settlement.Name.ToString())
                .ToList();

            if (destinations.Count == 0)
            {
                Notify(T(
                    "SSP_NPC_MARKET_NO_DESTINATION",
                    "You own no settlement. The captives remain prisoners."));
                return;
            }

            List<InquiryElement> elements = destinations
                .Select(settlement =>
                {
                    TextObject label = T(
                        "SSP_DESTINATION_SETTLEMENT_LABEL",
                        "{SETTLEMENT} ({TYPE})");

                    label.SetTextVariable("SETTLEMENT", settlement.Name);
                    label.SetTextVariable(
                        "TYPE",
                        GetSettlementTypeLabel(settlement));

                    return new InquiryElement(
                        settlement,
                        label.ToString(),
                        null,
                        true,
                        string.Empty);
                })
                .ToList();

            MBInformationManager.ShowMultiSelectionInquiry(
                new MultiSelectionInquiryData(
                    L("SSP_NPC_DESTINATION_TITLE", "Choose a destination"),
                    L(
                        "SSP_NPC_DESTINATION_TEXT",
                        "Select one settlement you own."),
                    elements,
                    true,
                    1,
                    1,
                    L("SSP_NPC_DESTINATION_USE", "Choose"),
                    L("SSP_CANCEL", "Cancel"),
                    selectedElements =>
                    {
                        Settlement destination = selectedElements == null
                            ? null
                            : selectedElements
                                .Select(element =>
                                    element.Identifier as Settlement)
                                .FirstOrDefault(settlement =>
                                    settlement != null);

                        if (destination == null)
                            return;

                        Dictionary<CharacterObject, int> cargo = purchased
                            .Where(entry =>
                                entry.Key != null &&
                                entry.Value > 0)
                            .ToDictionary(
                                entry => entry.Key,
                                entry => entry.Value);

                        if (cargo.Count == 0)
                            return;

                        ShowTransportFormationSelection(
                            seller,
                            destination,
                            cargo,
                            formation =>
                                CompleteNpcCaptiveTransport(
                                    seller,
                                    destination,
                                    cargo,
                                    false,
                                    formation));
                    },
                    selectedElements => { },
                    string.Empty),
                true);
        }
        private void RollbackYardTransportCargo(
            Settlement source,
            MobileParty carrier,
            IDictionary<CharacterObject, int> selected)
        {
            if (source == null ||
                source.Party == null ||
                carrier == null ||
                selected == null)
            {
                return;
            }

            foreach (KeyValuePair<CharacterObject, int> entry in selected)
            {
                if (entry.Key == null || entry.Value <= 0)
                    continue;

                if (entry.Key.IsHero && entry.Key.HeroObject != null)
                {
                    if (carrier.PrisonRoster.GetTroopCount(entry.Key) > 0)
                    {
                        TakePrisonerSilently(
                            source.Party,
                            entry.Key.HeroObject);

                        RemoveFromRoster(
                            source.Party.PrisonRoster,
                            entry.Key,
                            entry.Value);
                    }
                }
                else
                {
                    RemoveFromRoster(
                        carrier.PrisonRoster,
                        entry.Key,
                        entry.Value);
                }
            }
        }
        private void CompleteAutonomousTraderPurchase(
            MobileParty trader,
            Dictionary<CharacterObject, int> selected)
        {
            NpcTransportOrder order =
                FindNpcTransportOrder(trader);

            if (trader == null ||
                order == null ||
                !order.IsAutonomousTrader ||
                order.Phase != NpcTransportPhase.Outbound ||
                trader.PrisonRoster == null ||
                MobileParty.MainParty == null ||
                MobileParty.MainParty.Party == null ||
                MobileParty.MainParty.PrisonRoster == null ||
                Hero.MainHero == null ||
                selected == null)
            {
                return;
            }

            Dictionary<CharacterObject, int> picks = selected
                .Where(entry =>
                    entry.Key != null &&
                    entry.Value > 0)
                .ToDictionary(
                    entry => entry.Key,
                    entry => entry.Value);

            if (picks.Count == 0)
                return;

            if (picks.Keys.Any(character =>
                    !IsNormalFootTroop(character)))
            {
                Notify(T(
                    "SSP_NPC_MARKET_INVALID_CHARACTER",
                    "Only unmounted troops from the normal troop tree can be purchased."));
                return;
            }

            int price = GetNpcMarketTotalPrice(picks);

            if (price <= 0)
                return;

            if (Hero.MainHero.Gold < price)
            {
                TextObject notEnough = T(
                    "SSP_NOT_ENOUGH_GOLD",
                    "Not enough denars. Required: {PRICE}");

                notEnough.SetTextVariable("PRICE", price);
                Notify(notEnough);
                return;
            }

            if (!TryRemoveNormalFootTroops(
                    trader.PrisonRoster,
                    picks))
            {
                Notify(T(
                    "SSP_AUTONOMOUS_TRADER_STOCK_CHANGED",
                    "Some selected slaves are no longer available."));
                return;
            }

            foreach (KeyValuePair<CharacterObject, int> entry in picks)
            {
                MobileParty.MainParty.PrisonRoster.AddToCounts(
                    entry.Key,
                    entry.Value);
            }

            GiveGoldAction.ApplyBetweenCharacters(
                Hero.MainHero,
                null,
                price,
                true);

            order.TotalCaptives =
                trader.PrisonRoster.TotalManCount;

            TextObject bought = T(
                "SSP_AUTONOMOUS_TRADER_BOUGHT",
                "Purchased {COUNT} slave(s) from the caravan for {PRICE} denars.");

            bought.SetTextVariable("COUNT", picks.Values.Sum());
            bought.SetTextVariable("PRICE", price);
            Notify(bought);

            if (trader.PrisonRoster.TotalManCount != 0)
                return;

            Settlement seller =
                Settlement.Find(order.SellerSettlementId);

            if (seller != null)
            {
                order.Phase =
                    NpcTransportPhase.ReturningAfterTake;

                SetTransportPartyDestination(
                    trader,
                    seller);
            }
            else
            {
                FinishNpcTransport(order, trader);
            }
        }
        private const int EnslavedLordRelationPenalty = -20;
        private string GetOrRestoreNpcTraderKingdomId(
    NpcTransportOrder order)
        {
            if (order == null || !order.IsAutonomousTrader)
                return string.Empty;

            if (!string.IsNullOrEmpty(order.OriginKingdomId))
                return order.OriginKingdomId;

            MobileParty party = MobileParty.All.FirstOrDefault(
                candidate =>
                    candidate != null &&
                    candidate.StringId == order.PartyId);

            IFaction faction =
                party != null && party.Party != null
                    ? party.Party.MapFaction
                    : null;

            if (faction == null)
            {
                Settlement seller =
                    Settlement.Find(order.SellerSettlementId);

                if (seller != null &&
                    seller.OwnerClan != null &&
                    seller.OwnerClan.Kingdom != null)
                {
                    faction = seller.OwnerClan.Kingdom;
                }
            }

            if (faction != null)
                order.OriginKingdomId = faction.StringId;

            return order.OriginKingdomId ?? string.Empty;
        }

        private int CountActiveAutonomousTradersForKingdom(
            string kingdomId)
        {
            if (string.IsNullOrEmpty(kingdomId))
                return 0;

            return _npcTransportOrders.Count(order =>
                order != null &&
                order.IsAutonomousTrader &&
                GetOrRestoreNpcTraderKingdomId(order) == kingdomId);
        }
        private void WithdrawSelectedWorkersToPrisoners(
    Settlement settlement,
    Dictionary<CharacterObject, int> selected)
        {
            if (settlement == null ||
                Clan.PlayerClan == null ||
                settlement.OwnerClan != Clan.PlayerClan ||
                MobileParty.MainParty == null ||
                selected == null)
            {
                return;
            }

            List<SlaveRecord> recordsToRemove = new List<SlaveRecord>();

            // تحقق من توفر كل العمال قبل تعديل أي سجل.
            foreach (KeyValuePair<CharacterObject, int> entry in selected)
            {
                if (entry.Key == null || entry.Key.IsHero || entry.Value <= 0)
                    continue;

                List<SlaveRecord> matching = _slaves
                    .Where(record =>
                        record != null &&
                        record.Status == SlaveRecord.WorkingStatus &&
                        record.SettlementId == settlement.StringId &&
                        record.SourceTroopId == entry.Key.StringId &&
                        IsRegularWorkerRecord(record) &&
                        !recordsToRemove.Contains(record))
                    .Take(entry.Value)
                    .ToList();

                if (matching.Count != entry.Value)
                {
                    Notify(T(
                        "SSP_WITHDRAW_STOCK_CHANGED",
                        "Some selected workers are no longer available."));
                    return;
                }

                recordsToRemove.AddRange(matching);
            }

            if (recordsToRemove.Count == 0)
                return;

            foreach (KeyValuePair<CharacterObject, int> entry in selected)
            {
                if (entry.Key != null && !entry.Key.IsHero && entry.Value > 0)
                {
                    MobileParty.MainParty.PrisonRoster.AddToCounts(
                        entry.Key,
                        entry.Value);
                }
            }

            foreach (SlaveRecord record in recordsToRemove)
                _slaves.Remove(record);

            TextObject message = T(
                "SSP_WITHDRAW_TO_PRISONERS_COMPLETE",
                "{COUNT} worker(s) joined your prisoners.");
            message.SetTextVariable("COUNT", recordsToRemove.Count);
            Notify(message);
        }
        private void CompleteYardSlaveSale(
            Settlement settlement,
            Dictionary<CharacterObject, int> selected)
        {
            if (settlement == null ||
                settlement.Party == null ||
                Clan.PlayerClan == null ||
                settlement.OwnerClan != Clan.PlayerClan ||
                Hero.MainHero == null ||
                selected == null)
            {
                return;
            }

            Dictionary<CharacterObject, int> picks = selected
                .Where(entry =>
                    entry.Key != null &&
                    entry.Value > 0)
                .ToDictionary(
                    entry => entry.Key,
                    entry => entry.Value);

            if (picks.Count == 0)
                return;

            if (ContainsMountedRegularTroop(picks))
            {
                Notify(MountedTroopRestrictionText());
                return;
            }

            List<SlaveRecord> recordsToSell =
                new List<SlaveRecord>();

            foreach (KeyValuePair<CharacterObject, int> entry in picks)
            {
                if (entry.Key.HeroObject != null &&
                    entry.Value != 1)
                {
                    Notify(T(
                        "SSP_SELL_STOCK_CHANGED",
                        "Some selected workers are no longer available."));
                    return;
                }

                List<SlaveRecord> matching = _slaves
                    .Where(record =>
                        record != null &&
                        record.Status == SlaveRecord.WorkingStatus &&
                        record.SettlementId == settlement.StringId &&
                        record.SourceTroopId == entry.Key.StringId &&
                        IsSellableYardRecord(record) &&
                        !recordsToSell.Contains(record))
                    .Take(entry.Value)
                    .ToList();

                if (matching.Count != entry.Value)
                {
                    Notify(T(
                        "SSP_SELL_STOCK_CHANGED",
                        "Some selected workers are no longer available."));
                    return;
                }

                recordsToSell.AddRange(matching);
            }

            if (recordsToSell.Count == 0)
                return;

            int salePrice = GetNpcMarketTotalPrice(picks);

            if (salePrice <= 0)
                return;

            foreach (KeyValuePair<CharacterObject, int> entry in picks)
            {
                Hero hero = entry.Key.HeroObject;

                if (hero != null)
                {
                    TakePrisonerAction.Apply(
                        settlement.Party,
                        hero);
                }
                else
                {
                    settlement.Party.PrisonRoster.AddToCounts(
                        entry.Key,
                        entry.Value);
                }
            }

            foreach (SlaveRecord record in recordsToSell)
                _slaves.Remove(record);

            GiveGoldAction.ApplyBetweenCharacters(
                null,
                Hero.MainHero,
                salePrice,
                true);

            TextObject message = T(
                "SSP_YARD_SALE_COMPLETE",
                "Sold {COUNT} captive(s) for {PRICE} denars.");
            message.SetTextVariable("COUNT", recordsToSell.Count);
            message.SetTextVariable("PRICE", salePrice);
            Notify(message);
        }
        private void CompleteNpcMarketPurchase(
            Settlement seller,
            Dictionary<CharacterObject, int> selected)
        {
            SlaveModLog.Enter("SlaveSystemCampaignBehavior.CompleteNpcMarketPurchase");
            if (!IsMarketSettlement(seller) ||
                seller.Party == null ||
                Hero.MainHero == null ||
                MobileParty.MainParty == null ||
                selected == null)
            {
                return;
            }

            Dictionary<CharacterObject, int> picks = selected
                .Where(entry =>
                    entry.Key != null &&
                    entry.Value > 0)
                .ToDictionary(
                    entry => entry.Key,
                    entry => entry.Value);

            if (picks.Count == 0)
                return;

            if (seller.OwnerClan == Clan.PlayerClan)
            {
                int requested = picks.Values.Sum();
                int accepted;
                picks = FitSelectionToYardCapacity(
                    seller,
                    picks,
                    out accepted);
                if (accepted == 0)
                {
                    NotifyYardCapacity(seller, requested);
                    return;
                }

                if (accepted < requested)
                    NotifyYardCapacity(seller, requested);
            }

            if (picks.Keys.Any(character =>
                    !IsNormalFootTroop(character)))
            {
                Notify(T(
                    "SSP_NPC_MARKET_INVALID_CHARACTER",
                    "Only unmounted troops from the normal troop tree can be purchased."));
                return;
            }

            int purchasePrice =
                GetNpcMarketTotalPrice(picks);

            if (purchasePrice <= 0)
                return;

            if (Hero.MainHero.Gold < purchasePrice)
            {
                TextObject notEnough = T(
                    "SSP_NOT_ENOUGH_GOLD",
                    "Not enough denars. Required: {PRICE}");

                notEnough.SetTextVariable("PRICE", purchasePrice);
                Notify(notEnough);
                return;
            }

            if (!TryRemoveNormalFootTroops(
                    seller.Party.PrisonRoster,
                    picks))
            {
                Notify(T(
                    "SSP_NPC_MARKET_STOCK_CHANGED",
                    "Some selected captives are no longer available."));
                return;
            }

            foreach (KeyValuePair<CharacterObject, int> entry in picks)
            {
                MobileParty.MainParty.PrisonRoster.AddToCounts(
                    entry.Key,
                    entry.Value);
            }

            GiveGoldAction.ApplyBetweenCharacters(
                Hero.MainHero,
                null,
                purchasePrice,
                true);

            TextObject bought = T(
                "SSP_NPC_MARKET_BOUGHT",
                "Purchased {COUNT} captive(s) for {PRICE} denars.");

            bought.SetTextVariable("COUNT", picks.Values.Sum());
            bought.SetTextVariable("PRICE", purchasePrice);
            Notify(bought);

            if (seller.OwnerClan == Clan.PlayerClan)
            {
                CompleteNpcCaptiveTransport(
                    seller,
                    seller,
                    picks,
                    true);
                return;
            }

            ShowNpcPurchaseOutcomeChoice(
                seller,
                picks);
        }
        private void ShowNpcPurchaseOutcomeChoice(
    Settlement seller,
    Dictionary<CharacterObject, int> purchased)
        {
            TextObject body = T(
                "SSP_NPC_PURCHASE_OUTCOME_TEXT",
                "Choose whether to transport the purchased captives or keep them as prisoners.");
            body.SetTextVariable("COUNT", purchased.Values.Sum());

            InformationManager.ShowInquiry(
                new InquiryData(
                    L("SSP_NPC_PURCHASE_OUTCOME_TITLE",
                        "Purchased captives"),
                    body.ToString(),
                    true,
                    true,
                    L("SSP_NPC_TRANSFER_NOW",
                        "Transfer to a settlement"),
                    L("SSP_NPC_KEEP_PRISONERS",
                        "I'll take them"),
                    () => ShowNpcDestinationSelection(
                        seller,
                        new Dictionary<CharacterObject, int>(purchased)),
                    () => Notify(T(
                        "SSP_NPC_KEPT_AS_PRISONERS",
                        "The captives remain in your party's prisoner roster."))),
                true);
        }

        private static float EstimatePartyStrength(MobileParty party)
        {
            if (party == null ||
                party.Party == null ||
                party.Party.MemberRoster == null)
            {
                return 0f;
            }

            float strength = 0f;

            foreach (TroopRosterElement element
                     in party.Party.MemberRoster.GetTroopRoster())
            {
                if (element.Character == null || element.Number <= 0)
                    continue;

                int level = Math.Max(1, element.Character.Level);
                strength += level * (float)element.Number;
            }

            return strength;
        }
        private float _transportAiCheckTimer;
        private const float TransportAiCheckInterval = 0.5f;
        private const float TransportThreatRadius = 7f;
        private const float TransportThreatStrengthRatio = 1.20f;
        private readonly HashSet<string> _transportRouteInitialized =
            new HashSet<string>(StringComparer.Ordinal);

        private readonly HashSet<string> _transportThreatOverrides =
            new HashSet<string>(StringComparer.Ordinal);
        private void CompleteNpcCaptiveTransport(
            Settlement seller,
            Settlement destination,
            Dictionary<CharacterObject, int> purchased,
            bool convertDirectlyToYard = false,
            TransportFormationOption formation = null)
        {
            if (seller == null ||
                seller.Party == null ||
                destination == null ||
                Clan.PlayerClan == null ||
                destination.OwnerClan != Clan.PlayerClan ||
                Hero.MainHero == null ||
                MobileParty.MainParty == null ||
                MobileParty.MainParty.Party == null ||
                purchased == null)
            {
                return;
            }

            if (convertDirectlyToYard &&
                (Settlement.CurrentSettlement == null ||
                 Settlement.CurrentSettlement.StringId != destination.StringId))
            {
                return;
            }

            Dictionary<CharacterObject, int> picks = purchased
                .Where(entry =>
                    entry.Key != null &&
                    entry.Value > 0)
                .ToDictionary(
                    entry => entry.Key,
                    entry => entry.Value);

            if (picks.Count == 0)
                return;

            int requestedCaptives = picks.Values.Sum();
            if (convertDirectlyToYard)
            {
                int accepted;
                picks = FitSelectionToYardCapacity(
                    destination,
                    picks,
                    out accepted);
                if (accepted == 0)
                {
                    NotifyYardCapacity(destination, requestedCaptives);
                    return;
                }

                if (accepted < requestedCaptives)
                    NotifyYardCapacity(destination, requestedCaptives);
            }
            else if (requestedCaptives >
                     GetYardCapacityRemaining(destination))
            {
                NotifyYardCapacity(destination, requestedCaptives);
                return;
            }

            // يمنع الاستعباد والنقل إذا وصل فارس إلى هذا المسار
            // رغم فحوص شاشة الاختيار.
            if (ContainsMountedRegularTroop(picks))
            {
                Notify(MountedTroopRestrictionText());
                return;
            }

            if (!convertDirectlyToYard)
            {
                int transportFee;

                if (formation == null ||
                    !TryCalculateFormationTransportFee(
                        picks,
                        formation,
                        out transportFee))
                {
                    Notify(T(
                        "SSP_TRANSPORT_TIER_NOT_SET",
                        "A transport fee has not been defined for this cargo or escort. The captives remain prisoners."));
                    return;
                }

                if (Hero.MainHero.Gold < transportFee)
                {
                    TextObject notEnough = T(
                        "SSP_TRANSPORT_NOT_ENOUGH_GOLD",
                        "Not enough denars for transport. Required: {PRICE}. The captives remain prisoners.");

                    notEnough.SetTextVariable("PRICE", transportFee);
                    Notify(notEnough);
                    return;
                }

                int purchasePrice = GetNpcMarketTotalPrice(picks);

                if (purchasePrice <= 0 ||
                    !StartNpcCaptiveTransport(
                        seller,
                        destination,
                        picks,
                        purchasePrice,
                        transportFee,
                        formation))
                {
                    return;
                }

                GiveGoldAction.ApplyBetweenCharacters(
                    Hero.MainHero,
                    null,
                    transportFee,
                    true);

                return;
            }

            TroopRoster prisoners =
                MobileParty.MainParty.PrisonRoster;

            foreach (KeyValuePair<CharacterObject, int> entry in picks)
            {
                if (prisoners.GetTroopCount(entry.Key) < entry.Value ||
                    (entry.Key.HeroObject != null && entry.Value != 1))
                {
                    Notify(T(
                        "SSP_NPC_MARKET_STOCK_CHANGED",
                        "The captives are no longer in your prisoner roster."));
                    return;
                }
            }

            List<KeyValuePair<CharacterObject, int>> removed =
                new List<KeyValuePair<CharacterObject, int>>();

            foreach (KeyValuePair<CharacterObject, int> entry in picks)
            {
                int removedNow = RemoveFromRoster(
                    prisoners,
                    entry.Key,
                    entry.Value);

                if (removedNow != entry.Value)
                {
                    if (removedNow > 0)
                    {
                        prisoners.AddToCounts(
                            entry.Key,
                            removedNow);
                    }

                    foreach (KeyValuePair<CharacterObject, int> previous in removed)
                    {
                        prisoners.AddToCounts(
                            previous.Key,
                            previous.Value);
                    }

                    Notify(T(
                        "SSP_NPC_MARKET_STOCK_CHANGED",
                        "The captives are no longer in your prisoner roster."));
                    return;
                }

                removed.Add(entry);
            }

            foreach (KeyValuePair<CharacterObject, int> entry in picks)
            {
                for (int i = 0; i < entry.Value; i++)
                {
                    _slaves.Add(
                        CreateSlaveRecord(
                            entry.Key,
                            destination.StringId));
                }

                TransferSlaveMountsToPlayer(
                    entry.Key,
                    entry.Value,
                    seller.Party.ItemRoster);
            }

            TextObject message = T(
                "SSP_NPC_LOCAL_ENSLAVED",
                "Assigned {COUNT} purchased captive(s) to the slave yard in {SETTLEMENT}.");

            message.SetTextVariable("COUNT", picks.Values.Sum());
            message.SetTextVariable("SETTLEMENT", destination.Name);
            Notify(message);
        }
        private static bool IsEligiblePlayerSoldier(
    CharacterObject character)
        {
            return character != null &&
                   !character.IsHero &&
                   !character.IsTemplate &&
                   !string.IsNullOrEmpty(character.StringId) &&
                   character.Culture != null &&
                   !string.IsNullOrEmpty(character.Culture.StringId);
        }

        private static bool IsSameEquipmentElement(
            EquipmentElement first,
            EquipmentElement second)
        {
            return first.Item == second.Item &&
                   first.ItemModifier == second.ItemModifier;
        }

        private static void StripEquipmentSet(
            Equipment equipment,
            ItemRoster destination,
            List<EquipmentElement> rememberForOtherSet,
            List<EquipmentElement> duplicateCandidates,
            ItemObject preserveBodyItem = null)
        {
            if (equipment == null || destination == null)
                return;

            for (int i = 0;
                 i < (int)EquipmentIndex.NumEquipmentSetSlots;
                 i++)
            {
                EquipmentIndex slot = (EquipmentIndex)i;
                EquipmentElement element = equipment[slot];

                if (element.IsEmpty || element.Item == null)
                    continue;

                // أبقِ قميص اللّوتر في خانة الجسم إذا كان موجودًا مسبقًا.
                if (slot == EquipmentIndex.Body &&
                    preserveBodyItem != null &&
                    string.Equals(
                        element.Item.StringId,
                        preserveBodyItem.StringId,
                        StringComparison.Ordinal))
                {
                    continue;
                }

                int duplicateIndex = -1;

                if (duplicateCandidates != null)
                {
                    for (int j = 0; j < duplicateCandidates.Count; j++)
                    {
                        if (IsSameEquipmentElement(
                                element,
                                duplicateCandidates[j]))
                        {
                            duplicateIndex = j;
                            break;
                        }
                    }
                }

                // أزل القطعة من اللورد أولًا. إذا تعذرت إضافتها للمخزون،
                // أعدها إلى خانتها حتى لا تضيع.
                equipment[slot] = EquipmentElement.Invalid;

                if (duplicateIndex >= 0)
                {
                    duplicateCandidates.RemoveAt(duplicateIndex);
                    continue;
                }

                try
                {
                    destination.AddToCounts(element, 1);

                    if (rememberForOtherSet != null)
                        rememberForOtherSet.Add(element);
                }
                catch
                {
                    equipment[slot] = element;
                }
            }
        }

        private static void ConfiscateHeroEquipment(Hero hero)
        {
            if (hero == null ||
                !hero.IsAlive ||
                MobileParty.MainParty == null ||
                MobileParty.MainParty.ItemRoster == null)
            {
                return;
            }

            MBObjectManager objectManager = MBObjectManager.Instance;

            if (objectManager == null)
                return;

            // في C# نستخدم StringId بدون البادئة "Item." الموجودة في XML.
            ItemObject slaveClothingItem =
                objectManager.GetObject<ItemObject>(SlaveClothingItemId);

            // لا تنزع معدات اللورد إذا لم يُعثر على قطعة الملابس.
            if (slaveClothingItem == null ||
                !Equipment.IsItemFitsToSlot(
                    EquipmentIndex.Body,
                    slaveClothingItem))
            {
                return;
            }

            ItemRoster inventory = MobileParty.MainParty.ItemRoster;

            Equipment battleEquipment = hero.BattleEquipment;
            Equipment civilianEquipment = hero.CivilianEquipment;

            // نسجل معدات المعركة لتجنب إضافة القطعة نفسها مرتين
            // إذا ظهرت أيضًا في مجموعة الملابس المدنية.
            List<EquipmentElement> battleItems =
                new List<EquipmentElement>();

            StripEquipmentSet(
                battleEquipment,
                inventory,
                battleItems,
                null,
                slaveClothingItem);

            StripEquipmentSet(
                civilianEquipment,
                inventory,
                null,
                battleItems,
                slaveClothingItem);

            EquipmentElement slaveClothing =
                new EquipmentElement(slaveClothingItem);

            // نستخدم القطعة نفسها في المظهر العسكري والمدني.
            // لا نكتب فوق قطعة قديمة إذا فشلت مصادرتها وإضافتها للمخزون.
            if (battleEquipment != null)
            {
                EquipmentElement currentBody =
                    battleEquipment[EquipmentIndex.Body];

                if (currentBody.IsEmpty ||
                    currentBody.Item == slaveClothingItem)
                {
                    battleEquipment[EquipmentIndex.Body] = slaveClothing;
                }
            }

            if (civilianEquipment != null)
            {
                EquipmentElement currentBody =
                    civilianEquipment[EquipmentIndex.Body];

                if (currentBody.IsEmpty ||
                    currentBody.Item == slaveClothingItem)
                {
                    civilianEquipment[EquipmentIndex.Body] = slaveClothing;
                }
            }
        }
        private bool StartNpcCaptiveTransport(
            Settlement seller,
            Settlement destination,
            Dictionary<CharacterObject, int> purchased,
            int purchasePrice,
            int transportFee,
            TransportFormationOption formation)
        {
            if (seller == null ||
                destination == null ||
                seller.OwnerClan == null ||
                seller.Culture == null ||
                Clan.PlayerClan == null ||
                destination.OwnerClan != Clan.PlayerClan ||
                !IsMarketSettlement(destination) ||
                MobileParty.MainParty == null ||
                MobileParty.MainParty.Party == null ||
                purchased == null ||
                formation == null ||
                formation.GuardTroop == null)
            {
                return false;
            }

            int purchasedCount = purchased.Values.Sum();
            if (purchasedCount > GetYardCapacityRemaining(destination))
            {
                NotifyYardCapacity(destination, purchasedCount);
                return false;
            }

            if (ContainsMountedRegularTroop(purchased))
            {
                Notify(MountedTroopRestrictionText());
                return false;
            }

            int calculatedFee;

            if (!TryCalculateFormationTransportFee(
                    purchased,
                    formation,
                    out calculatedFee) ||
                calculatedFee != transportFee)
            {
                Notify(T(
                    "SSP_TRANSPORT_PRICE_CHANGED",
                    "The transport price changed. Please choose the formation again."));
                return false;
            }

            TroopRoster playerPrisoners =
                MobileParty.MainParty.PrisonRoster;

            foreach (KeyValuePair<CharacterObject, int> entry in purchased)
            {
                if (entry.Key == null ||
                    entry.Value <= 0 ||
                    playerPrisoners.GetTroopCount(entry.Key) < entry.Value ||
                    (entry.Key.HeroObject != null && entry.Value != 1))
                {
                    Notify(T(
                        "SSP_NPC_MARKET_STOCK_CHANGED",
                        "The captives are no longer in your prisoner roster."));
                    return false;
                }
            }

            CharacterObject captainTemplate = formation.GuardTroop;

            Hero captain = HeroCreator.CreateSpecialHero(
                captainTemplate,
                seller,
                seller.OwnerClan,
                seller.OwnerClan,
                30);

            if (captain == null)
            {
                Notify(T(
                    "SSP_NPC_TRANSPORT_FAILED",
                    "A carrier could not be hired. The captives remain prisoners."));
                return false;
            }

            string carrierMountId;
            string carrierHarnessId;

            GetCarrierMapVisualIds(
                captainTemplate,
                out carrierMountId,
                out carrierHarnessId);

            MobileParty carrier = null;

            try
            {
                carrier =
                    CustomPartyComponent.CreateCustomPartyWithTroopRoster(
                        seller.GatePosition,
                        3f,
                        seller,
                        T("SSP_NPC_CARRIER_NAME", "Captive Carrier"),
                        seller.OwnerClan,
                        TroopRoster.CreateDummyTroopRoster(),
                        TroopRoster.CreateDummyTroopRoster(),
                        captain,
                        carrierMountId,
                        carrierHarnessId,
                        0f,
                        false);

                if (carrier == null)
                {
                    throw new InvalidOperationException(
                        "The carrier party could not be created.");
                }

                if (captain.PartyBelongedTo != carrier)
                {
                    AddHeroToPartyAction.Apply(
                        captain,
                        carrier,
                        false);
                }

                carrier.PartyComponent.ChangePartyLeader(captain);

                int expectedCount = purchased.Values.Sum();

                int movedCount = MoveSelectedNpcPrisoners(
                    playerPrisoners,
                    carrier.Party,
                    purchased,
                    true);

                if (movedCount != expectedCount)
                {
                    throw new InvalidOperationException(
                        "Not all purchased captives could be placed in the carrier.");
                }

                if (!AddTransportFormationAndFood(carrier, formation))
                {
                    throw new InvalidOperationException(
                        "The escort or its food could not be added.");
                }

                SetTransportPartyDestination(carrier, destination);

                _npcTransportOrders.Add(new NpcTransportOrder
                {
                    PartyId = carrier.StringId,
                    SellerSettlementId = seller.StringId,
                    DestinationSettlementId = destination.StringId,
                    CaptainHeroId = captain.StringId,
                    Phase = NpcTransportPhase.Outbound,
                    PurchasePrice = purchasePrice,
                    TransportFee = transportFee,
                    TotalCaptives = expectedCount,
                    IsAutonomousTrader = false,
                    IsYardTransfer = false,
                    OriginKingdomId =
                        seller.OwnerClan.Kingdom != null
                            ? seller.OwnerClan.Kingdom.StringId
                            : string.Empty
                });

                return true;
            }
            catch (Exception)
            {
                if (carrier != null)
                {
                    MoveAllNpcPrisoners(
                        carrier.PrisonRoster,
                        MobileParty.MainParty.Party);

                    using (CarrierTransferNotificationScope.Begin())
                    {
                        SlaveCarrierSpeedFloorPatch.Unregister(carrier);
                        DestroyPartyAction.Apply(null, carrier);
                    }
                }

                RemoveTemporaryCarrierHero(
                    captain.StringId,
                    carrier != null
                        ? carrier.StringId
                        : string.Empty);

                Notify(T(
                    "SSP_NPC_TRANSPORT_FAILED",
                    "A carrier could not be hired. The captives remain prisoners."));
                return false;
            }
        }
        private static int MoveSelectedNpcPrisoners(
            TroopRoster sourceRoster,
            PartyBase destinationParty,
            IDictionary<CharacterObject, int> selected,
            bool suppressNotifications = false)
        {
            if (sourceRoster == null ||
                destinationParty == null ||
                selected == null)
            {
                return 0;
            }

            int movedTotal = 0;

            foreach (KeyValuePair<CharacterObject, int> entry in selected)
            {
                CharacterObject character = entry.Key;
                int requested = entry.Value;

                if (character == null || requested <= 0)
                    continue;

                Hero hero = character.HeroObject;

                if (hero != null)
                {
                    int before =
                        destinationParty.PrisonRoster.GetTroopCount(character);

                    if (suppressNotifications)
                    {
                        TakePrisonerSilently(destinationParty, hero);
                    }
                    else
                    {
                        TakePrisonerAction.Apply(destinationParty, hero);
                    }

                    int after =
                        destinationParty.PrisonRoster.GetTroopCount(character);

                    movedTotal += Math.Max(
                        0,
                        Math.Min(requested, after - before));
                }
                else
                {
                    int removed = RemoveFromRoster(
                        sourceRoster,
                        character,
                        requested);

                    if (removed > 0)
                    {
                        destinationParty.PrisonRoster.AddToCounts(
                            character,
                            removed);

                        movedTotal += removed;
                    }
                }
            }

            return movedTotal;
        }
        private static int MoveAllNpcPrisoners(
            TroopRoster sourceRoster,
            PartyBase destinationParty)
        {
            if (sourceRoster == null || destinationParty == null)
                return 0;

            Dictionary<CharacterObject, int> counts =
                new Dictionary<CharacterObject, int>();

            foreach (TroopRosterElement element in sourceRoster.GetTroopRoster())
            {
                if (element.Character != null && element.Number > 0)
                    counts[element.Character] = element.Number;
            }

            // MoveAllNpcPrisoners مستخدمة لمسارات القوافل وإرجاع حمولتها.
            return MoveSelectedNpcPrisoners(
                sourceRoster,
                destinationParty,
                counts,
                true);
        }


        private int _npcMarketMarkupPercent = 25;
        private NpcTransportOrder FindNpcTransportOrder(MobileParty party)
        {
            if (party == null)
                return null;

            return _npcTransportOrders.FirstOrDefault(
                order => order != null &&
                         order.PartyId == party.StringId);
        }

        private NpcTransportOrder GetCurrentNpcTransportOrder()
        {
            Hero speaker = Hero.OneToOneConversationHero;

            if (speaker == null || speaker.PartyBelongedTo == null)
                return null;

            return FindNpcTransportOrder(speaker.PartyBelongedTo);
        }

        private bool IsCurrentNpcTransportCarrier()
        {
            NpcTransportOrder order = GetCurrentNpcTransportOrder();

            if (order == null ||
                order.IsAutonomousTrader ||
                order.IsYardTransfer ||
                order.Phase != NpcTransportPhase.Outbound)
            {
                return false;
            }
            Hero speaker = Hero.OneToOneConversationHero;
            MobileParty carrier =
                speaker != null ? speaker.PartyBelongedTo : null;

            Settlement destination =
                Settlement.Find(order.DestinationSettlementId);

            if (carrier == null || destination == null)
                return false;

            MBTextManager.SetTextVariable(
                "COUNT",
                carrier.PrisonRoster.TotalManCount,
                false);

            MBTextManager.SetTextVariable(
                "SETTLEMENT",
                destination.Name,
                false);

            return true;
        }

        private void RegisterNpcTransportDialogues(
            CampaignGameStarter starter)
        {
            starter.AddDialogLine(
            "ssp_npc_carrier_battle_thanks",
            "start",
            "close_window",
            "{=SSP_NPC_CARRIER_BATTLE_THANKS}Thank you for coming to our aid, my lord. We will continue our journey now.",
            IsCurrentCarrierBattleThanks,
            FinishCarrierBattleThanksDialogue,
            DialoguePriority + 100);
            starter.AddDialogLine(
                "ssp_npc_carrier_greeting",
                "start",
                "ssp_npc_carrier_options",
                "{=SSP_NPC_CARRIER_GREETING}My lord, we bear {COUNT} slaves toward {SETTLEMENT}. How shall we proceed?",
                IsCurrentNpcTransportCarrier,
                null,
                DialoguePriority + 1);

            starter.AddPlayerLine(
                "ssp_npc_carrier_take",
                "ssp_npc_carrier_options",
                "close_window",
                "{=SSP_NPC_CARRIER_TAKE}I'll take them.",
                IsCurrentNpcTransportCarrier,
                TakeCaptivesFromNpcCarrier,
                DialoguePriority + 1);

            starter.AddPlayerLine(
                "ssp_npc_carrier_refund",
                "ssp_npc_carrier_options",
                "close_window",
                "{=SSP_NPC_CARRIER_REFUND}Turn back to the trader. I request a refund.",
                IsCurrentNpcTransportCarrier,
                RequestNpcTransportRefund,
                DialoguePriority + 1);

            starter.AddPlayerLine(
                "ssp_npc_carrier_leave",
                "ssp_npc_carrier_options",
                "close_window",
                "{=SSP_NPC_CARRIER_LEAVE}Carry on to {SETTLEMENT}; I shall not interfere.",
                IsCurrentNpcTransportCarrier,
                EndNpcTransportConversation,
                DialoguePriority + 1);
        }

        private void TakeCaptivesFromNpcCarrier()
        {
            NpcTransportOrder order = GetCurrentNpcTransportOrder();
            Hero speaker = Hero.OneToOneConversationHero;

            MobileParty carrier =
                speaker != null ? speaker.PartyBelongedTo : null;

            Settlement seller = order != null
                ? Settlement.Find(order.SellerSettlementId)
                : null;

            if (order != null &&
                carrier != null &&
                seller != null &&
                MobileParty.MainParty != null &&
                MobileParty.MainParty.Party != null)
            {
                int moved = MoveAllNpcPrisoners(
                    carrier.PrisonRoster,
                    MobileParty.MainParty.Party);

                if (moved > 0)
                {
                    order.Phase =
                        NpcTransportPhase.ReturningAfterTake;

                    SetTransportPartyDestination(carrier, seller);
                }
            }

            EndNpcTransportConversation();
        }

        private void RequestNpcTransportRefund()
        {
            NpcTransportOrder order = GetCurrentNpcTransportOrder();
            Hero speaker = Hero.OneToOneConversationHero;

            MobileParty carrier =
                speaker != null ? speaker.PartyBelongedTo : null;

            Settlement seller = order != null
                ? Settlement.Find(order.SellerSettlementId)
                : null;

            if (order != null &&
                carrier != null &&
                seller != null)
            {
                order.Phase = NpcTransportPhase.ReturningForRefund;
                SetTransportPartyDestination(carrier, seller);
            }

            EndNpcTransportConversation();
        }
        private void EndNpcTransportConversation()
        {
            if (PlayerEncounter.Current != null)
                PlayerEncounter.Finish(true);
        }

        private void OnNpcTransportSettlementEntered(
            MobileParty party,
            Settlement settlement,
            Hero hero)
        {
            if (party == null || settlement == null)
                return;

            NpcTransportOrder order = FindNpcTransportOrder(party);

            if (order == null)
                return;

            if (order.Phase == NpcTransportPhase.Outbound &&
                settlement.StringId == order.DestinationSettlementId)
            {
                order.PendingDeliveryAtDestination = true;
                _pendingTransportArrivalPartyIds.Remove(party.StringId);
                CompleteTransportDelivery(order, party, settlement);
                return;
            }

            if (settlement.StringId != order.SellerSettlementId)
                return;

            if (order.Phase == NpcTransportPhase.ReturningForRefund)
            {
                order.PendingRefundAtSellerArrival = true;
                QueueTransportArrival(party, order);
                return;
            }

            if (order.Phase == NpcTransportPhase.ReturningAfterTake)
                QueueTransportArrival(party, order);
        }
        private void QueueTransportArrival(
    MobileParty party,
    NpcTransportOrder order)
        {
            string partyId = party != null ? party.StringId : null;

            if (string.IsNullOrEmpty(partyId) && order != null)
                partyId = order.PartyId;

            if (!string.IsNullOrEmpty(partyId))
                _pendingTransportArrivalPartyIds.Add(partyId);
        }

        private void ProcessPendingTransportArrivals()
        {
            if (_pendingTransportArrivalPartyIds.Count == 0)
                return;

            foreach (string partyId in _pendingTransportArrivalPartyIds.ToList())
            {
                NpcTransportOrder order = _npcTransportOrders.FirstOrDefault(
                    item => item != null && item.PartyId == partyId);

                MobileParty carrier = MobileParty.All.FirstOrDefault(
                    item => item != null && item.StringId == partyId);

                if (order == null || carrier == null)
                {
                    _pendingTransportArrivalPartyIds.Remove(partyId);
                    continue;
                }

                Settlement current = carrier.CurrentSettlement;

                // أحيانًا لا تُحدّث اللعبة المستوطنة الحالية إلا بعد حدث الوصول.
                if (current == null)
                    continue;

                bool atDestination =
                    order.Phase == NpcTransportPhase.Outbound &&
                    current.StringId == order.DestinationSettlementId;

                bool atSeller =
                    current.StringId == order.SellerSettlementId;

                bool returningForRefund =
                    order.Phase == NpcTransportPhase.ReturningForRefund &&
                    atSeller;

                bool returningAfterTake =
                    order.Phase == NpcTransportPhase.ReturningAfterTake &&
                    atSeller;

                if (!atDestination &&
                    !returningForRefund &&
                    !returningAfterTake)
                {
                    _pendingTransportArrivalPartyIds.Remove(partyId);
                    continue;
                }

                // احذفها قبل التنفيذ؛ قد يؤدي التنفيذ إلى تدمير القافلة.
                _pendingTransportArrivalPartyIds.Remove(partyId);

                if (atDestination)
                {
                    order.PendingDeliveryAtDestination = true;

                    CompleteTransportDelivery(order, carrier, current);

                    continue;
                }

                if (returningForRefund)
                {
                    order.PendingRefundAtSellerArrival = true;

                    TryCompletePendingNpcTransportRefund(
                        order,
                        carrier,
                        current);

                    continue;
                }

                FinishNpcTransport(order, carrier);
            }
        }

        private void TryCompletePendingNpcTransportDeliveries(
            Settlement settlement)
        {
            if (settlement == null)
                return;

            List<NpcTransportOrder> candidates = _npcTransportOrders
                .Where(order =>
                    order != null &&
                    order.Phase == NpcTransportPhase.Outbound &&
                    order.DestinationSettlementId == settlement.StringId)
                .ToList();

            foreach (NpcTransportOrder order in candidates)
            {
                MobileParty carrier = MobileParty.All.FirstOrDefault(
                    candidate =>
                        candidate != null &&
                        candidate.StringId == order.PartyId);

                if (carrier == null)
                    continue;

                // لا تسلّم الحمولة إذا غادر الناقل الوجهة؛ TickTransportOrders
                // سيعيد توجيهه عندما ينتهي التهديد.
                if (carrier.CurrentSettlement == null ||
                    carrier.CurrentSettlement.StringId != settlement.StringId)
                {
                    continue;
                }

                order.PendingDeliveryAtDestination = true;

                CompleteTransportDelivery(order, carrier, settlement);
            }
        }
        private void CompleteTransportDelivery(
            NpcTransportOrder order,
            MobileParty carrier,
            Settlement destination)
        {
            if (order == null ||
                carrier == null ||
                destination == null ||
                order.CompletionInProgress)
            {
                return;
            }

            if (order.IsAutonomousTrader)
            {
                CompleteAutonomousTraderDelivery(
                    order,
                    carrier,
                    destination);
            }
            else if (order.IsYardTransfer)
            {
                CompleteYardSlaveTransportDelivery(
                    order,
                    carrier,
                    destination);
            }
            else
            {
                CompletePlayerTransportDelivery(
                    order,
                    carrier,
                    destination);
            }
        }

        private void CompleteYardSlaveTransportDelivery(
            NpcTransportOrder order,
            MobileParty carrier,
            Settlement destination)
        {
            if (order == null ||
                carrier == null ||
                destination == null ||
                order.CompletionInProgress)
            {
                return;
            }

            if (destination.OwnerClan != Clan.PlayerClan ||
                !IsMarketSettlement(destination))
            {
                order.PendingDeliveryAtDestination = false;

                if (!TryRedirectPlayerTransport(
                        order,
                        carrier,
                        destination))
                {
                    order.PendingDeliveryAtDestination = true;
                }

                return;
            }

            int before = carrier.PrisonRoster.TotalManCount;

            int delivered = ConvertYardTransportCargoToYard(
                carrier,
                destination);

            if (carrier.PrisonRoster.TotalManCount > 0)
            {
                delivered += ForceDeliverRemainingYardCargo(
                    carrier,
                    destination);
            }

            order.TotalCaptives =
                carrier.PrisonRoster.TotalManCount;

            if (carrier.PrisonRoster.TotalManCount == 0)
            {
                order.PendingDeliveryAtDestination = false;
                TextObject complete = T(
                "SSP_YARD_TRANSPORT_COMPLETE",
                "Delivered {COUNT} slave(s) to the yard in {SETTLEMENT}.");
                complete.SetTextVariable("COUNT", delivered);
                complete.SetTextVariable("SETTLEMENT", destination.Name);
                Notify(complete);
                FinishNpcTransport(order, carrier);
                return;
            }

            if (delivered > 0 &&
                carrier.PrisonRoster.TotalManCount < before)
            {
                order.DeliveryRetryCount = 0;
            }
            else
            {
                order.DeliveryRetryCount++;
            }

            order.PendingDeliveryAtDestination = true;

            if (order.DeliveryRetryCount < 3)
                return;

            order.DeliveryRetryCount = 0;
            order.PendingDeliveryAtDestination = false;

            if (!TryRedirectPlayerTransport(
                    order,
                    carrier,
                    destination))
            {
                order.PendingDeliveryAtDestination = true;
            }
        }

        private int ForceDeliverRemainingYardCargo(
            MobileParty carrier,
            Settlement destination)
        {
            if (carrier == null ||
                destination == null ||
                carrier.PrisonRoster == null)
            {
                return 0;
            }

            string transitMarker =
                GetYardTransitMarker(carrier.StringId);
            List<TroopRosterElement> remainingCargo = carrier.PrisonRoster
                .GetTroopRoster()
                .Where(element =>
                    element.Character != null &&
                    element.Number > 0)
                .ToList();
            int delivered = 0;

            foreach (TroopRosterElement element in remainingCargo)
            {
                CharacterObject character = element.Character;
                List<SlaveRecord> records = _slaves
                    .Where(record =>
                        record != null &&
                        record.Status == SlaveRecord.WorkingStatus &&
                        record.SettlementId == transitMarker &&
                        record.SourceTroopId == character.StringId)
                    .Take(element.Number)
                    .ToList();

                int moved = 0;

                if (character.IsHero &&
                    character.HeroObject != null &&
                    destination.Party != null)
                {
                    int before = destination.Party.PrisonRoster
                        .GetTroopCount(character);
                    TakePrisonerSilently(
                        destination.Party,
                        character.HeroObject);
                    int added = Math.Max(
                        0,
                        destination.Party.PrisonRoster
                            .GetTroopCount(character) - before);
                    moved += RemoveFromRoster(
                        destination.Party.PrisonRoster,
                        character,
                        added);
                }

                // At the destination, do not leave unconvertible cargo aboard
                // the carrier: assign its yard records here and empty the roster
                // so the transport party can be destroyed immediately.
                moved += RemoveFromRoster(
                    carrier.PrisonRoster,
                    character,
                    element.Number);

                for (int i = 0; i < Math.Min(records.Count, moved); i++)
                    records[i].SettlementId = destination.StringId;

                delivered += moved;
            }

            return delivered;
        }

        private int ConvertYardTransportCargoToYard(
            MobileParty carrier,
            Settlement destination)
        {
            if (carrier == null || destination == null)
                return 0;

            string transitMarker =
                GetYardTransitMarker(carrier.StringId);

            List<TroopRosterElement> cargo = carrier.PrisonRoster
                .GetTroopRoster()
                .Where(element =>
                    element.Character != null &&
                    element.Number > 0)
                .ToList();

            int total = 0;

            foreach (TroopRosterElement element in cargo)
            {
                CharacterObject character = element.Character;

                List<SlaveRecord> records = _slaves
                    .Where(record =>
                        record != null &&
                        record.Status == SlaveRecord.WorkingStatus &&
                        record.SettlementId == transitMarker &&
                        record.SourceTroopId == character.StringId)
                    .Take(element.Number)
                    .ToList();

                int requested = records.Count;

                if (requested <= 0)
                    continue;

                int transferred;

                if (character.HeroObject != null)
                {
                    if (destination.Party == null)
                        continue;

                    int before =
                        destination.Party.PrisonRoster.GetTroopCount(character);

                    TakePrisonerSilently(
                        destination.Party,
                        character.HeroObject);

                    int after =
                        destination.Party.PrisonRoster.GetTroopCount(character);

                    int added = Math.Max(
                        0,
                        Math.Min(requested, after - before));

                    transferred = RemoveFromRoster(
                        destination.Party.PrisonRoster,
                        character,
                        added);
                }
                else
                {
                    transferred = RemoveFromRoster(
                        carrier.PrisonRoster,
                        character,
                        requested);
                }

                for (int i = 0; i < transferred; i++)
                    records[i].SettlementId = destination.StringId;

                total += transferred;
            }

            return total;
        }
        private void CompleteAutonomousTraderDelivery(
            NpcTransportOrder order,
            MobileParty carrier,
            Settlement destination)
        {
            if (order == null ||
                carrier == null ||
                destination == null ||
                order.DestinationSettlementId != destination.StringId)
            {
                return;
            }

            if (destination.Party == null)
            {
                if (!TryRedirectAutonomousTrader(
                        order,
                        carrier,
                        destination))
                {
                    order.PendingDeliveryAtDestination = true;
                }

                return;
            }

            int before = carrier.PrisonRoster.TotalManCount;

            int delivered = MoveAllNpcPrisoners(
                carrier.PrisonRoster,
                destination.Party);

            order.TotalCaptives =
                carrier.PrisonRoster.TotalManCount;

            if (carrier.PrisonRoster.TotalManCount == 0)
            {
                order.PendingDeliveryAtDestination = false;
                FinishNpcTransport(order, carrier);
                return;
            }

            if (delivered > 0 &&
                carrier.PrisonRoster.TotalManCount < before)
            {
                order.DeliveryRetryCount = 0;
            }
            else
            {
                order.DeliveryRetryCount++;
            }

            if (order.DeliveryRetryCount >= 3)
            {
                order.DeliveryRetryCount = 0;

                if (!TryRedirectAutonomousTrader(
                        order,
                        carrier,
                        destination))
                {
                    order.PendingDeliveryAtDestination = true;
                }

                return;
            }

            order.PendingDeliveryAtDestination = true;
        }
        private void CompletePlayerTransportDelivery(
            NpcTransportOrder order,
            MobileParty carrier,
            Settlement destination)
        {
            if (order == null ||
                carrier == null ||
                destination == null)
            {
                return;
            }

            if (destination.OwnerClan != Clan.PlayerClan ||
                !IsMarketSettlement(destination))
            {
                order.PendingDeliveryAtDestination = false;

                if (!TryRedirectPlayerTransport(
                        order,
                        carrier,
                        destination) &&
                    !ReturnNpcTransportForRefund(order, carrier))
                {
                    order.PendingDeliveryAtDestination = true;
                }

                return;
            }

            int before = carrier.PrisonRoster.TotalManCount;

            int delivered = ConvertNpcTransportCargoToYard(
                carrier,
                destination);

            if (carrier.PrisonRoster.TotalManCount == 0)
            {
                order.PendingDeliveryAtDestination = false;
                FinishNpcTransport(order, carrier);
                return;
            }

            if (delivered > 0 &&
                carrier.PrisonRoster.TotalManCount < before)
            {
                order.DeliveryRetryCount = 0;
            }
            else
            {
                order.DeliveryRetryCount++;
            }

            order.PendingDeliveryAtDestination = true;

            if (order.DeliveryRetryCount < 3)
                return;

            order.DeliveryRetryCount = 0;
            order.PendingDeliveryAtDestination = false;

            if (!TryRedirectPlayerTransport(
                    order,
                    carrier,
                    destination) &&
                !ReturnNpcTransportForRefund(order, carrier))
            {
                order.PendingDeliveryAtDestination = true;
            }
        }
        private bool TryRedirectPlayerTransport(
            NpcTransportOrder order,
            MobileParty carrier,
            Settlement failedDestination)
        {
            if (order == null ||
                carrier == null ||
                Clan.PlayerClan == null)
            {
                return false;
            }

            string failedId = failedDestination != null
                ? failedDestination.StringId
                : order.DestinationSettlementId;

            Settlement origin = failedDestination != null
                ? failedDestination
                : Settlement.Find(order.DestinationSettlementId);

            bool hasHeroCargo = carrier.PrisonRoster
                .GetTroopRoster()
                .Any(element =>
                    element.Character != null &&
                    element.Character.IsHero &&
                    element.Number > 0);

            List<Settlement> alternatives = Settlement.All
                .Where(settlement =>
                    settlement != null &&
                    settlement.OwnerClan == Clan.PlayerClan &&
                    settlement.StringId != failedId &&
                    IsMarketSettlement(settlement) &&
                    (!hasHeroCargo || settlement.Party != null))
                .OrderBy(settlement =>
                    origin == null
                        ? 0f
                        : GetSettlementDistanceSquared(origin, settlement))
                .ToList();

            if (alternatives.Count == 0)
                return false;

            Settlement next = alternatives[0];

            order.DestinationSettlementId = next.StringId;
            order.PendingDeliveryAtDestination = false;
            order.DeliveryRetryCount = 0;

            SetTransportPartyDestination(carrier, next);

            return true;
        }

        private bool ReturnNpcTransportForRefund(
            NpcTransportOrder order,
            MobileParty carrier)
        {
            if (order == null || carrier == null)
                return false;

            Settlement seller = Settlement.Find(order.SellerSettlementId);

            if (seller == null)
                return false;

            order.Phase = NpcTransportPhase.ReturningForRefund;
            order.PendingDeliveryAtDestination = false;
            order.PendingRefundAtSellerArrival = false;
            order.DeliveryRetryCount = 0;

            SetTransportPartyDestination(carrier, seller);

            return true;
        }

        private void TryCompletePendingNpcTransportRefunds(
            Settlement settlement)
        {
            if (settlement == null ||
                settlement.Party == null)
            {
                return;
            }

            List<NpcTransportOrder> pending = _npcTransportOrders
                .Where(order =>
                    order != null &&
                    !order.IsAutonomousTrader &&
                    !order.IsYardTransfer &&
                    order.Phase == NpcTransportPhase.ReturningForRefund &&
                    order.PendingRefundAtSellerArrival &&
                    order.SellerSettlementId == settlement.StringId)
                .ToList();

            foreach (NpcTransportOrder order in pending)
            {
                MobileParty carrier = MobileParty.All.FirstOrDefault(
                    candidate =>
                        candidate != null &&
                        candidate.StringId == order.PartyId);

                if (carrier == null ||
                    carrier.CurrentSettlement == null ||
                    carrier.CurrentSettlement.StringId != settlement.StringId)
                {
                    // لا تصرف الاسترداد بينما الناقل خارج مستوطنة البائع.
                    continue;
                }

                TryCompletePendingNpcTransportRefund(
                    order,
                    carrier,
                    settlement);
            }
        }
        private static bool HasUsableSlaveTroopName(
    CharacterObject character)
        {
            if (character == null || character.Name == null)
                return false;

            string name = character.Name.ToString();

            if (string.IsNullOrWhiteSpace(name))
                return false;

            name = name.Trim();

            string id = character.StringId ?? string.Empty;

            if (!string.IsNullOrWhiteSpace(id) &&
                string.Equals(
                    name,
                    id.Trim(),
                    StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            if (!string.IsNullOrEmpty(id) &&
                (id.IndexOf(
                     "tournament_template_",
                     StringComparison.OrdinalIgnoreCase) >= 0 ||
                 id.IndexOf(
                     "battle_equipment",
                     StringComparison.OrdinalIgnoreCase) >= 0))
            {
                return false;
            }

            bool looksLikeRawId =
                name.IndexOf('_') >= 0 &&
                name.All(characterNameCharacter =>
                    char.IsLetterOrDigit(characterNameCharacter) ||
                    characterNameCharacter == '_' ||
                    characterNameCharacter == '-' ||
                    characterNameCharacter == '.');

            return !looksLikeRawId;
        }

        private static bool IsValidFallbackSlaveTroop(
            CharacterObject character)
        {
            if (character == null ||
                character.IsHero ||
                character.IsTemplate ||
                character.IsMounted ||
                string.IsNullOrEmpty(character.StringId) ||
                character.Name == null)
            {
                return false;
            }

            string name = character.Name.ToString();

            if (string.IsNullOrWhiteSpace(name))
                return false;

            name = name.Trim();

            if (string.Equals(
                    name,
                    character.StringId,
                    StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            return !(name.IndexOf('_') >= 0 &&
                     name.All(c =>
                         char.IsLetterOrDigit(c) ||
                         c == '_' ||
                         c == '-' ||
                         c == '.'));
        }

        private static CharacterObject GetNonMountedSlaveVersion(
            CharacterObject original)
        {
            if (original == null ||
                original.IsHero ||
                !original.IsMounted)
            {
                return original;
            }

            if (original.Culture == null)
                return original;

            IEnumerable<CharacterObject> registeredCharacters;
            MBObjectManager objectManager = MBObjectManager.Instance;

            if (objectManager != null)
            {
                registeredCharacters =
                    objectManager.GetObjectTypeList<CharacterObject>();
            }
            else
            {
                registeredCharacters = CharacterObject.All;
            }

            if (registeredCharacters == null)
                return original;

            string cultureId = original.Culture.StringId;

            // كل الخيارات محصورة في ثقافة الجندي الأصلية.
            List<CharacterObject> sameCultureTroops = registeredCharacters
                .Where(candidate =>
                    candidate != null &&
                    !candidate.IsHero &&
                    !candidate.IsTemplate &&
                    !string.IsNullOrEmpty(candidate.StringId) &&
                    candidate.Culture != null &&
                    candidate.Culture.StringId == cultureId)
                .ToList();

            // أول اختيار: أقرب رتبة سابقة غير راكبة في شجرة الترقية نفسها.
            HashSet<string> visitedIds =
                new HashSet<string>(StringComparer.Ordinal);

            if (!string.IsNullOrEmpty(original.StringId))
                visitedIds.Add(original.StringId);

            List<CharacterObject> frontier =
                new List<CharacterObject> { original };

            while (frontier.Count > 0)
            {
                HashSet<string> frontierIds = new HashSet<string>(
                    frontier
                        .Where(character =>
                            character != null &&
                            !string.IsNullOrEmpty(character.StringId))
                        .Select(character => character.StringId),
                    StringComparer.Ordinal);

                if (frontierIds.Count == 0)
                    break;

                List<CharacterObject> previousRanks = sameCultureTroops
                    .Where(candidate =>
                        !visitedIds.Contains(candidate.StringId) &&
                        candidate.UpgradeTargets != null &&
                        candidate.UpgradeTargets.Any(target =>
                            target != null &&
                            !string.IsNullOrEmpty(target.StringId) &&
                            frontierIds.Contains(target.StringId)))
                    .OrderByDescending(candidate => candidate.Tier)
                    .ThenByDescending(candidate => candidate.Level)
                    .ToList();

                if (previousRanks.Count == 0)
                    break;

                foreach (CharacterObject previousRank in previousRanks)
                    visitedIds.Add(previousRank.StringId);

                CharacterObject nonMountedAncestor = previousRanks
                    .Where(candidate =>
                        candidate.Tier < original.Tier &&
                        IsValidFallbackSlaveTroop(candidate))
                    .OrderByDescending(candidate => candidate.Tier)
                    .ThenByDescending(candidate => candidate.Level)
                    .FirstOrDefault();

                if (nonMountedAncestor != null)
                    return nonMountedAncestor;

                frontier = previousRanks;
            }

            // ثاني اختيار: أعلى رتبة أقل من الأصل، من الثقافة نفسها.
            CharacterObject lowerRankFromSameCulture =
                sameCultureTroops
                    .Where(candidate =>
                        candidate.Tier < original.Tier &&
                        IsValidFallbackSlaveTroop(candidate))
                    .OrderByDescending(candidate => candidate.Tier)
                    .ThenByDescending(candidate => candidate.Level)
                    .FirstOrDefault();

            if (lowerRankFromSameCulture != null)
                return lowerRankFromSameCulture;

            // ثالث اختيار: الجندي الأساسي للثقافة، إذا كان غير راكب.
            CharacterObject basicTroop = original.Culture.BasicTroop;

            if (basicTroop != null &&
                basicTroop.Culture != null &&
                basicTroop.Culture.StringId == cultureId &&
                IsValidFallbackSlaveTroop(basicTroop))
            {
                return basicTroop;
            }

            // رابع اختيار: أقرب جندي غير راكب من الثقافة نفسها.
            CharacterObject nearestSameCultureTroop =
                sameCultureTroops
                    .Where(IsValidFallbackSlaveTroop)
                    .OrderBy(candidate =>
                        Math.Abs(candidate.Tier - original.Tier))
                    .ThenByDescending(candidate => candidate.Tier)
                    .ThenByDescending(candidate => candidate.Level)
                    .FirstOrDefault();

            // لا نستخدم ثقافة أخرى أبدًا. إذا لم يوجد أي جندي غير راكب
            // في هذه الثقافة، نُبقي النوع الأصلي بدل خلط الثقافات.
            return nearestSameCultureTroop ?? original;
        }
        private void NormalizeLoadedMountedSlaveRecords()
        {
            foreach (SlaveRecord record in _slaves.ToList())
            {
                if (record == null ||
                    record.Status != SlaveRecord.WorkingStatus)
                {
                    continue;
                }

                if (record.IsHero ||
                    !string.IsNullOrEmpty(record.HeroId))
                {
                    Hero enslavedLord = null;

                    if (!string.IsNullOrEmpty(record.HeroId))
                    {
                        enslavedLord = Hero.FindFirst(
                            hero => hero != null &&
                                    hero.StringId == record.HeroId);
                    }

                    if (enslavedLord == null &&
                        !string.IsNullOrEmpty(record.SourceTroopId))
                    {
                        CharacterObject heroCharacter =
                            CharacterObject.Find(record.SourceTroopId);

                        enslavedLord =
                            heroCharacter != null
                                ? heroCharacter.HeroObject
                                : null;
                    }

                    if (enslavedLord != null && enslavedLord.IsAlive)
                        ConfiscateHeroEquipment(enslavedLord);

                    continue;
                }

                if (string.IsNullOrEmpty(record.SourceTroopId))
                    continue;

                if (!string.IsNullOrEmpty(record.SettlementId) &&
                    record.SettlementId.StartsWith(
                        YardTransitMarkerPrefix,
                        StringComparison.Ordinal))
                {
                    continue;
                }

                CharacterObject character =
                    CharacterObject.Find(record.SourceTroopId);

                if (character == null || character.IsHero)
                    continue;

                if (IsNormalFootTroop(character))
                    continue;

                if (MobileParty.MainParty != null &&
                    MobileParty.MainParty.PrisonRoster != null)
                {
                    MobileParty.MainParty.PrisonRoster.AddToCounts(
                        character,
                        1);
                }

                _slaves.Remove(record);
            }
        }
        private void TryCompletePendingNpcTransportRefund(
            NpcTransportOrder order,
            MobileParty carrier,
            Settlement seller)
        {
            if (order == null ||
                carrier == null ||
                seller == null ||
                order.Phase != NpcTransportPhase.ReturningForRefund ||
                order.SellerSettlementId != seller.StringId)
            {
                return;
            }

            if (carrier.CurrentSettlement == null)
                return;

            if (carrier.CurrentSettlement.StringId != seller.StringId)
                return;

            if (seller.Party == null)
            {
                order.PendingRefundAtSellerArrival = true;
                return;
            }

            int returned = MoveAllNpcPrisoners(
                carrier.PrisonRoster,
                seller.Party);

            if (carrier.PrisonRoster.TotalManCount > 0 ||
                returned <= 0)
            {
                order.PendingRefundAtSellerArrival = true;
                return;
            }

            order.PendingRefundAtSellerArrival = false;

            int refund = CalculateNpcTransportRefund(order);

            _pendingTransportRefund = AddRefundSafely(
                _pendingTransportRefund,
                refund);
            TextObject ready = T(
            "SSP_NPC_REFUND_READY",
            "The slaves have been returned to the trader. {PRICE} denars are ready to collect from a town, castle, or village menu.");
            ready.SetTextVariable("PRICE", refund);
            Notify(ready);
            FinishNpcTransport(order, carrier);
        }
        private int ConvertNpcTransportCargoToYard(
            MobileParty carrier,
            Settlement destination)
        {
            if (carrier == null || destination == null)
                return 0;

            ItemRoster sourceMountItems = null;

            NpcTransportOrder order =
                FindNpcTransportOrder(carrier);

            if (order != null)
            {
                Settlement seller =
                    Settlement.Find(order.SellerSettlementId);

                if (seller != null && seller.Party != null)
                    sourceMountItems = seller.Party.ItemRoster;
            }

            List<TroopRosterElement> cargo = carrier.PrisonRoster
                .GetTroopRoster()
                .Where(element =>
                    element.Character != null &&
                    element.Number > 0)
                .ToList();

            int total = 0;

            foreach (TroopRosterElement element in cargo)
            {
                CharacterObject character = element.Character;

                if (!IsNormalFootTroop(character))
                {
                    if (MobileParty.MainParty != null &&
                        MobileParty.MainParty.Party != null)
                    {
                        Dictionary<CharacterObject, int> rejectedCargo =
                            new Dictionary<CharacterObject, int>
                            {
                        { character, element.Number }
                            };

                        MoveSelectedNpcPrisoners(
                            carrier.PrisonRoster,
                            MobileParty.MainParty.Party,
                            rejectedCargo,
                            true);
                    }

                    continue;
                }

                List<SlaveRecord> records =
                    new List<SlaveRecord>();

                bool recordsAreValid = true;

                for (int i = 0; i < element.Number; i++)
                {
                    SlaveRecord record =
                        CreateSlaveRecord(
                            character,
                            destination.StringId);

                    if (record == null)
                    {
                        recordsAreValid = false;
                        break;
                    }

                    records.Add(record);
                }

                if (!recordsAreValid)
                {
                    if (MobileParty.MainParty != null &&
                        MobileParty.MainParty.Party != null)
                    {
                        Dictionary<CharacterObject, int> rejectedCargo =
                            new Dictionary<CharacterObject, int>
                            {
                        { character, element.Number }
                            };

                        MoveSelectedNpcPrisoners(
                            carrier.PrisonRoster,
                            MobileParty.MainParty.Party,
                            rejectedCargo,
                            true);
                    }

                    continue;
                }

                int transferred = RemoveFromRoster(
                    carrier.PrisonRoster,
                    character,
                    element.Number);

                if (transferred <= 0)
                    continue;

                if (transferred != element.Number)
                {
                    if (MobileParty.MainParty != null &&
                        MobileParty.MainParty.Party != null)
                    {
                        MobileParty.MainParty.PrisonRoster.AddToCounts(
                            character,
                            transferred);
                    }

                    continue;
                }

                foreach (SlaveRecord record in records)
                    _slaves.Add(record);

                TransferSlaveMountsToPlayer(
                    character,
                    transferred,
                    sourceMountItems);

                total += transferred;
            }

            return total;
        }
        private void OnNpcTransportPartyDestroyed(
            MobileParty party,
            PartyBase destroyerParty)
        {
            NpcTransportOrder order = FindNpcTransportOrder(party);

            string partyId = party != null
                ? party.StringId
                : order != null
                    ? order.PartyId
                    : null;

            if (party != null)
                CarrierSlaveEscortMapVisualPatch.RemoveForCarrier(party);

            if (!string.IsNullOrEmpty(partyId))
            {
                SlaveCarrierSpeedFloorPatch.Unregister(partyId);
                _transportThreatOverrides.Remove(partyId);
                _transportRouteInitialized.Remove(partyId);
                _pendingCarrierBattleThanks.Remove(partyId);

                if (_activeCarrierBattleThanksPartyId == partyId)
                    _activeCarrierBattleThanksPartyId = null;
            }

            if (order == null)
                return;

            // احذف الطلب أولًا لمنع معالجة حدث التدمير نفسه مرتين.
            _npcTransportOrders.Remove(order);

            using (CarrierTransferNotificationScope.Begin())
            {
                if (destroyerParty != null &&
                    party != null &&
                    party.PrisonRoster != null &&
                    party.PrisonRoster.TotalManCount > 0)
                {
                    MoveAllNpcPrisoners(
                        party.PrisonRoster,
                        destroyerParty);
                }

                if (order.IsYardTransfer)
                {
                    string marker =
                        GetYardTransitMarker(order.PartyId);

                    if (!string.IsNullOrEmpty(marker))
                    {
                        _slaves.RemoveAll(record =>
                            record != null &&
                            record.SettlementId == marker);
                    }
                }

                RemoveTemporaryCarrierHero(
                    order.CaptainHeroId,
                    partyId);
            }
        }

        private void FinishNpcTransport(
            NpcTransportOrder order,
            MobileParty party)
        {
            if (order == null || order.CompletionInProgress)
                return;

            // لا تحذف ناقلًا ما زالت فيه أسرى.
            if (party != null &&
                party.PrisonRoster != null &&
                party.PrisonRoster.TotalManCount > 0)
            {
                return;
            }

            order.CompletionInProgress = true;

            string partyId = party != null
                ? party.StringId
                : order.PartyId;

            if (party != null)
                CarrierSlaveEscortMapVisualPatch.RemoveForCarrier(party);

            if (!string.IsNullOrEmpty(partyId))
            {
                SlaveCarrierSpeedFloorPatch.Unregister(partyId);
                _transportThreatOverrides.Remove(partyId);
                _transportRouteInitialized.Remove(partyId);
                _pendingCarrierBattleThanks.Remove(partyId);

                if (_activeCarrierBattleThanksPartyId == partyId)
                    _activeCarrierBattleThanksPartyId = null;
            }

            using (CarrierTransferNotificationScope.Begin())
            {
                // أزل القائد المؤقت قبل تدمير مجموعته؛ تركه حيًا كقائد
                // قد يجعل اللعبة تعيد إنشاء مجموعة له بعد حذف الناقل.
                RemoveTemporaryCarrierHero(
                    order.CaptainHeroId,
                    partyId);

                // أفرغ حراس الناقل أيضًا؛ وجود أفراد في MemberRoster قد
                // يمنع تدمير المجموعة أو يجعلها تبقى على الخريطة بعد التسليم.
                if (party != null && party.MemberRoster != null)
                {
                    foreach (TroopRosterElement member in party.MemberRoster
                                 .GetTroopRoster()
                                 .Where(element =>
                                     element.Character != null &&
                                     element.Number > 0)
                                 .ToList())
                    {
                        RemoveFromRoster(
                            party.MemberRoster,
                            member.Character,
                            member.Number);
                    }
                }

                // اترك الطلب مسجلًا خلال التدمير، ليعالجه حدث
                // OnNpcTransportPartyDestroyed إن وصل.
                if (party != null)
                    DestroyPartyAction.Apply(null, party);

                // مسار احتياطي: إذا لم يعالج حدث التدمير الطلب،
                // نظّفه هنا. Contains يمنع حذف القائد مرتين.
                if (_npcTransportOrders.Contains(order))
                {
                    _npcTransportOrders.Remove(order);

                    if (order.IsYardTransfer)
                    {
                        string marker =
                            GetYardTransitMarker(order.PartyId);

                        if (!string.IsNullOrEmpty(marker))
                        {
                            _slaves.RemoveAll(record =>
                                record != null &&
                                record.SettlementId == marker);
                        }
                    }

                    RemoveTemporaryCarrierHero(
                        order.CaptainHeroId,
                        partyId);
                }
            }

            if (party != null)
                CarrierSlaveEscortMapVisualPatch.RemoveForCarrier(party);
        }
        private static void RemoveTemporaryCarrierHero(
            string heroId,
            string partyId)
        {
            if (string.IsNullOrEmpty(heroId))
                return;

            Hero captain = Hero.FindFirst(
                hero => hero != null && hero.StringId == heroId);

            if (captain == null ||
                !captain.IsAlive ||
                captain.IsPrisoner)
            {
                return;
            }

            if (captain.PartyBelongedTo != null &&
                captain.PartyBelongedTo.StringId != partyId)
            {
                return;
            }

            using (CarrierTransferNotificationScope.Begin())
            {
                KillCharacterAction.ApplyByRemove(
                    captain,
                    false,
                    false);
            }
        }
        private static int CalculateNpcTransportRefund(
            NpcTransportOrder order)
        {
            if (order == null)
                return 0;

            long amount =
                (long)Math.Max(0, order.PurchasePrice) +
                (long)Math.Max(0, order.TransportFee) * 60L / 100L;

            return (int)Math.Min(amount, (long)int.MaxValue);
        }

        private static int AddRefundSafely(int current, int addition)
        {
            long total =
                (long)Math.Max(0, current) +
                Math.Max(0, addition);

            return (int)Math.Min(total, (long)int.MaxValue);
        }

        private void AddNpcTransportRefundEntry(
            CampaignGameStarter starter,
            string menuId,
            string optionId)
        {
            starter.AddGameMenuOption(
                menuId,
                optionId,
                "{=SSP_NPC_REFUND_CLAIM}Collect refund ({PRICE} denars)",
                CanClaimNpcTransportRefund,
                ClaimNpcTransportRefund,
                false,
                -1);
        }

        private bool CanClaimNpcTransportRefund(MenuCallbackArgs args)
        {
            args.optionLeaveType = GameMenuOption.LeaveType.Trade;

            if (_pendingTransportRefund <= 0 ||
                Hero.MainHero == null)
            {
                return false;
            }

            MBTextManager.SetTextVariable(
                "PRICE",
                _pendingTransportRefund,
                false);

            return true;
        }

        private void ClaimNpcTransportRefund(MenuCallbackArgs args)
        {
            if (_pendingTransportRefund <= 0 ||
                Hero.MainHero == null)
            {
                return;
            }

            int amount = _pendingTransportRefund;
            _pendingTransportRefund = 0;

            GiveGoldAction.ApplyBetweenCharacters(
                null,
                Hero.MainHero,
                amount,
                true);

            TextObject claimed = T(
                "SSP_NPC_REFUND_CLAIMED",
                "Collected {PRICE} denars in refunds.");
            claimed.SetTextVariable("PRICE", amount);
            Notify(claimed);
        }

        private string SerializeNpcTransportOrders()
        {
            return string.Join(
                "\n",
                _npcTransportOrders
                    .Where(order => order != null)
                    .Select(order =>
                        Encode(order.PartyId) + "|" +
                        Encode(order.SellerSettlementId) + "|" +
                        Encode(order.DestinationSettlementId) + "|" +
                        Encode(order.CaptainHeroId) + "|" +
                        ((int)order.Phase).ToString(
                            CultureInfo.InvariantCulture) + "|" +
                        order.PurchasePrice.ToString(
                            CultureInfo.InvariantCulture) + "|" +
                        order.TransportFee.ToString(
                            CultureInfo.InvariantCulture) + "|" +
                        order.TotalCaptives.ToString(
                            CultureInfo.InvariantCulture) + "|" +
                        (order.IsAutonomousTrader ? "1" : "0") + "|" +
                        (order.PendingRefundAtSellerArrival ? "1" : "0") + "|" +
                        (order.PendingDeliveryAtDestination ? "1" : "0") + "|" +
                        order.DeliveryRetryCount.ToString(
                            CultureInfo.InvariantCulture) + "|" +
                        Encode(order.OriginKingdomId) + "|" +
                        (order.IsYardTransfer ? "1" : "0")));
        }
        private static List<NpcTransportOrder> DeserializeNpcTransportOrders(
            string payload)
        {
            List<NpcTransportOrder> result =
                new List<NpcTransportOrder>();

            if (string.IsNullOrEmpty(payload))
                return result;

            string[] lines = payload.Split(
                new[] { '\n' },
                StringSplitOptions.RemoveEmptyEntries);

            foreach (string line in lines)
            {
                string[] fields = line.Split('|');

                int phase;
                int purchasePrice;
                int transportFee;
                int totalCaptives;
                int deliveryRetryCount = 0;

                if (fields.Length < 8 ||
                    fields.Length > 14 ||
                    !int.TryParse(
                        fields[4],
                        NumberStyles.Integer,
                        CultureInfo.InvariantCulture,
                        out phase) ||
                    !int.TryParse(
                        fields[5],
                        NumberStyles.Integer,
                        CultureInfo.InvariantCulture,
                        out purchasePrice) ||
                    !int.TryParse(
                        fields[6],
                        NumberStyles.Integer,
                        CultureInfo.InvariantCulture,
                        out transportFee) ||
                    !int.TryParse(
                        fields[7],
                        NumberStyles.Integer,
                        CultureInfo.InvariantCulture,
                        out totalCaptives) ||
                    phase < 0 ||
                    phase > 2)
                {
                    continue;
                }

                if (fields.Length >= 12 &&
                    !int.TryParse(
                        fields[11],
                        NumberStyles.Integer,
                        CultureInfo.InvariantCulture,
                        out deliveryRetryCount))
                {
                    continue;
                }

                result.Add(new NpcTransportOrder
                {
                    PartyId = Decode(fields[0]),
                    SellerSettlementId = Decode(fields[1]),
                    DestinationSettlementId = Decode(fields[2]),
                    CaptainHeroId = Decode(fields[3]),
                    Phase = (NpcTransportPhase)phase,
                    PurchasePrice = Math.Max(0, purchasePrice),
                    TransportFee = Math.Max(0, transportFee),
                    TotalCaptives = Math.Max(0, totalCaptives),

                    IsAutonomousTrader =
                        fields.Length >= 9 && fields[8] == "1",

                    PendingRefundAtSellerArrival =
                        fields.Length >= 10 && fields[9] == "1",

                    PendingDeliveryAtDestination =
                        fields.Length >= 11 && fields[10] == "1",

                    DeliveryRetryCount = Math.Max(
                        0,
                        Math.Min(3, deliveryRetryCount)),

                    OriginKingdomId =
                        fields.Length >= 13
                            ? Decode(fields[12])
                            : string.Empty,
                    IsYardTransfer =
                    fields.Length >= 14 &&
                    fields[13] == "1"

                });
            }

            return result;
        }
        private static bool TryGetTransportTierSurcharge(
            int tier,
            out int surcharge)
        {
            switch (tier)
            {
                case 1:
                    surcharge = 20;
                    return true;

                case 2:
                    surcharge = 35;
                    return true;

                case 3:
                    surcharge = 50;
                    return true;

                case 4:
                    surcharge = 90;
                    return true;

                default:
                    surcharge = 10;
                    return false;
            }
        }

        private static bool TryCalculateNpcTransportFee(
            IDictionary<CharacterObject, int> selected,
            out int fee)
        {
            fee = 0;

            if (selected == null)
                return false;

            bool hasSelected = false;
            long total = NpcTransportBaseFee;

            foreach (KeyValuePair<CharacterObject, int> entry in selected)
            {
                if (entry.Key == null || entry.Value <= 0)
                    continue;

                hasSelected = true;

                // الأبطال لا تضاف لهم رسوم Tier؛ يطبق رسم الأساس فقط.
                if (entry.Key.IsHero)
                    continue;

                // نستخدم شرائح الأسعار المتاحة: Tier 1 إلى Tier 4.
                int chargedTier = Math.Max(
                    1,
                    Math.Min(4, entry.Key.Tier));

                int surcharge;

                if (!TryGetTransportTierSurcharge(
                        chargedTier,
                        out surcharge))
                {
                    return false;
                }

                total += (long)surcharge * entry.Value;
            }

            if (!hasSelected)
                return false;

            fee = (int)Math.Min(total, (long)int.MaxValue);
            return true;
        }
        private int GetNpcMarketTotalPrice(
            IDictionary<CharacterObject, int> selected)
        {
            long total = 0;

            if (selected == null)
                return 0;

            foreach (KeyValuePair<CharacterObject, int> entry in selected)
            {
                if (entry.Key == null || entry.Value <= 0)
                    continue;

                total += (long)GetMarketPrice(entry.Key) * entry.Value;
            }

            return (int)Math.Min(total, (long)int.MaxValue);
        }

        private int GetMarketPrice(CharacterObject character)
        {
            if (_transferMode == TransferMode.SellNpcPrisoners &&
                character != null &&
                !character.IsHero)
            {
                Settlement seller =
                    string.IsNullOrEmpty(_transferSettlementId)
                        ? null
                        : Settlement.Find(_transferSettlementId);

                return GetNpcTroopSalePrice(
                    character,
                    seller != null ? seller.Culture : null);
            }

            return GetMarketListingPrice(
                character,
                true);
        }

        private int GetMarketListingPrice(
            CharacterObject character,
            bool applyNpcMarkup)
        {
            long price = GetMarketValue(character);

            int dailyPercent =
                GetDailyMarketPricePercent(character);

            price =
                (price * dailyPercent + 99L) / 100L;

            if (applyNpcMarkup &&
                IsNpcCaptivePurchaseMode(_transferMode))
            {
                int markup = Math.Max(
                    20,
                    Math.Min(30, _npcMarketMarkupPercent));

                price =
                    (price * (100L + markup) + 99L) / 100L;
            }

            return (int)Math.Min(
                1300000L,
                Math.Max(50L, price));
        }

        private static int GetDailyMarketPricePercent(
            CharacterObject character)
        {
            int daySlot =
                Math.Max(0, GetCurrentCampaignDay()) % 41;

            int tier = character != null
                ? Math.Max(0, character.Tier) % 41
                : 0;

            long seed =
                ((long)daySlot * 37L +
                 (long)tier * 13L) % 41L;

            string cultureId = string.Empty;

            if (character != null)
            {
                if (character.Culture != null &&
                    !string.IsNullOrEmpty(character.Culture.StringId))
                {
                    cultureId = character.Culture.StringId;
                }
                else if (!string.IsNullOrEmpty(character.StringId))
                {
                    cultureId = character.StringId;
                }
            }

            for (int i = 0; i < cultureId.Length; i++)
            {
                seed = (seed * 31L + cultureId[i]) % 41L;
            }

            return 80 + (int)seed;
        }

        private static int GetDailyNpcMarketMarkupPercent()
        {
            int daySlot =
                Math.Max(0, GetCurrentCampaignDay()) % 11;

            return 20 + daySlot;
        }

        private int GetNpcTroopSalePrice(
            CharacterObject troop,
            CultureObject marketCulture)
        {
            if (!IsEligiblePlayerSoldier(troop) ||
                marketCulture == null)
            {
                return 0;
            }

            CharacterObject marketSlave =
                GetReferenceSlaveTroop(marketCulture);

            if (marketSlave == null)
                return 0;

            // هذا السعر هو سعر وحدة عبد المدينة قبل هامش شراء NPC.
            int referencePrice =
                GetMarketListingPrice(marketSlave, false);

            if (referencePrice <= 1)
                return 0;

            int tier = Math.Max(
                0,
                Math.Min(6, troop.Tier));

            int sharePercent = 20 + tier * 10;

            long tierPrice =
                (long)referencePrice * sharePercent / 100L;

            // يبقى سعر بيع كل جندي أقل من سعر وحدة العبد المرجعية.
            long maximumBelowSlavePrice =
                (long)referencePrice - 1L;

            return (int)Math.Max(
                1L,
                Math.Min(tierPrice, maximumBelowSlavePrice));
        }

        private int GetNpcSaleTotalPrice(
            IDictionary<CharacterObject, int> selected,
            CultureObject marketCulture)
        {
            if (selected == null)
                return 0;

            long total = 0;

            foreach (KeyValuePair<CharacterObject, int> entry in selected)
            {
                if (entry.Key == null || entry.Value <= 0)
                    continue;

                int unitPrice;

                if (entry.Key.IsHero)
                {
                    if (entry.Key.HeroObject == null ||
                        entry.Value != 1)
                    {
                        return 0;
                    }

                    unitPrice =
                        GetMarketListingPrice(entry.Key, false);
                }
                else
                {
                    if (!IsEligiblePlayerSoldier(entry.Key))
                        return 0;

                    unitPrice =
                        GetNpcTroopSalePrice(entry.Key, marketCulture);
                }

                if (unitPrice <= 0)
                    return 0;

                total += (long)unitPrice * entry.Value;
            }

            return (int)Math.Min(
                total,
                (long)int.MaxValue);
        }
        /// <summary>
        /// فئة وحدة العبيد من معرّفها: رجال / نساء / أطفال.
        /// أي شخصية غير معروفة تُعامل معاملة الرجال (نسبة 100%).
        /// </summary>
        private static SlaveTroopCategory GetSlaveTroopCategory(
            CharacterObject character)
        {
            if (IsBasicSlaveTroopShape(character))
            {
                string id = character.StringId;

                if (id.StartsWith(
                        ChildrenSlaveTroopPrefix,
                        StringComparison.Ordinal))
                {
                    return SlaveTroopCategory.Children;
                }

                if (id.StartsWith(
                        WomenSlaveTroopPrefix,
                        StringComparison.Ordinal))
                {
                    return SlaveTroopCategory.Women;
                }

                if (id.StartsWith(
                        FallbackSlaveTroopPrefix,
                        StringComparison.Ordinal))
                {
                    string rest = id.Substring(
                        FallbackSlaveTroopPrefix.Length);

                    if (rest.StartsWith(
                            "children",
                            StringComparison.Ordinal))
                    {
                        return SlaveTroopCategory.Children;
                    }

                    if (rest.StartsWith(
                            "women",
                            StringComparison.Ordinal))
                    {
                        return SlaveTroopCategory.Women;
                    }
                }
            }

            return SlaveTroopCategory.Men;
        }

        /// <summary>
        /// نسبة السعر حسب الفئة: النساء 75% والأطفال 50% من سعر الرجال.
        /// </summary>
        private static int GetSlaveCategoryPricePercent(
            CharacterObject character)
        {
            switch (GetSlaveTroopCategory(character))
            {
                case SlaveTroopCategory.Women:
                    return 75;
                case SlaveTroopCategory.Children:
                    return 50;
                default:
                    return 100;
            }
        }

        private int GetMarketValue(CharacterObject character)
        {
            long price = 250L;

            if (character != null)
            {
                int tier = Math.Max(0, character.Tier);
                int pricedTier = Math.Min(20, tier);

                long tierBasePrice = 100L * (1L << pricedTier);

                price =
                    tierBasePrice +
                    Math.Max(0, character.Level) * 5L;

                Hero hero = character.HeroObject;

                if (character.IsHero || hero != null)
                {
                    long abilityBonus = 0;

                    if (hero != null)
                    {
                        abilityBonus =
                            hero.GetSkillValue(DefaultSkills.Leadership) * 10L +
                            hero.GetSkillValue(DefaultSkills.Tactics) * 8L +
                            hero.GetSkillValue(DefaultSkills.Steward) * 6L +
                            hero.GetSkillValue(DefaultSkills.Charm) * 4L +
                            hero.GetSkillValue(DefaultSkills.Trade) * 3L;
                    }

                    price +=
                        1500L +
                        character.Level * 25L +
                        abilityBonus;

                    if (hero != null && hero.Clan != null)
                    {
                        if (hero.Clan.Kingdom != null &&
                            hero.Clan.Kingdom.Leader == hero)
                        {
                            price *= 3L;
                        }
                        else if (hero.Clan.Leader == hero)
                        {
                            price *= 2L;
                        }
                    }
                }
            }

            // سعر مختلف لكل فئة: النساء 75% والأطفال 50% من الرجال.
            int categoryPercent =
                GetSlaveCategoryPricePercent(character);

            if (categoryPercent != 100)
            {
                price = price * categoryPercent / 100L;
            }

            return (int)Math.Min(
                1000000L,
                Math.Max(50L, price));
        }
        private static string GetSettlementTypeLabel(Settlement settlement)
        {
            if (settlement == null)
            {
                return T(
                    "SSP_SETTLEMENT_TYPE_OTHER",
                    "Settlement").ToString();
            }

            if (settlement.IsTown)
            {
                return T(
                    "SSP_SETTLEMENT_TYPE_TOWN",
                    "Town").ToString();
            }

            if (settlement.IsCastle)
            {
                return T(
                    "SSP_SETTLEMENT_TYPE_CASTLE",
                    "Castle").ToString();
            }

            if (settlement.IsVillage)
            {
                return T(
                    "SSP_SETTLEMENT_TYPE_VILLAGE",
                    "Village").ToString();
            }

            return T(
                "SSP_SETTLEMENT_TYPE_OTHER",
                "Settlement").ToString();
        }
        private void WithdrawSelectedWorkers(
            Settlement settlement,
            Dictionary<CharacterObject, int> selected)
        {
            if (settlement == null ||
                Clan.PlayerClan == null ||
                settlement.OwnerClan != Clan.PlayerClan ||
                MobileParty.MainParty == null ||
                selected == null)
            {
                return;
            }

            List<SlaveRecord> recordsToRemove =
                new List<SlaveRecord>();

            // تحقّق من كل الكميات قبل تعديل أي سجل.
            foreach (KeyValuePair<CharacterObject, int> entry in selected)
            {
                if (entry.Key == null ||
                    entry.Key.IsHero ||
                    entry.Value <= 0)
                {
                    continue;
                }

                List<SlaveRecord> matching = _slaves
                    .Where(s =>
                        s.Status == SlaveRecord.WorkingStatus &&
                        s.SettlementId == settlement.StringId &&
                        s.SourceTroopId == entry.Key.StringId &&
                        IsRegularWorkerRecord(s) &&
                        !recordsToRemove.Contains(s))
                    .Take(entry.Value)
                    .ToList();

                if (matching.Count != entry.Value)
                {
                    Notify(T(
                        "SSP_WITHDRAW_STOCK_CHANGED",
                        "Some selected workers are no longer available."));
                    return;
                }

                recordsToRemove.AddRange(matching);
            }

            if (recordsToRemove.Count == 0)
                return;

            foreach (KeyValuePair<CharacterObject, int> entry in selected)
            {
                if (entry.Key != null &&
                    !entry.Key.IsHero &&
                    entry.Value > 0)
                {
                    MobileParty.MainParty.MemberRoster.AddToCounts(
                        entry.Key,
                        entry.Value);
                }
            }

            foreach (SlaveRecord record in recordsToRemove)
                _slaves.Remove(record);

            TextObject message = T(
                "SSP_WITHDRAW_COMPLETE",
                "{COUNT} worker(s) joined your troops.");
            message.SetTextVariable("COUNT", recordsToRemove.Count);
            Notify(message);
        }

        private void CanUseNothing()
        {
        }


        private void EnslaveSelectedPrisoners(
            Settlement settlement,
            Dictionary<CharacterObject, int> selected)
        {
            SlaveModLog.Enter("SlaveSystemCampaignBehavior.EnslaveSelectedPrisoners");
            if (settlement == null ||
                selected == null ||
                MobileParty.MainParty == null)
            {
                return;
            }

            bool hasInvalidTroop = selected.Any(entry =>
            {
                if (entry.Value <= 0)
                    return false;

                CharacterObject character = entry.Key;

                if (character == null)
                    return true;

                if (character.IsHero)
                    return character.HeroObject == null;

                return IsSlaveSystemTroop(character) ||
                       !IsEligiblePlayerSoldier(character);
            });

            if (hasInvalidTroop)
            {
                Notify(T(
                    "SSP_ENSLAVE_INVALID_CHARACTER",
                    "One or more selected prisoners cannot be enslaved."));
                return;
            }

            int requestedTotal = selected.Values.Sum();
            int acceptedCount;
            Dictionary<CharacterObject, int> accepted =
                FitSelectionToYardCapacity(
                    settlement,
                    selected,
                    out acceptedCount);

            if (acceptedCount == 0)
            {
                NotifyYardCapacity(settlement, requestedTotal);
                return;
            }

            if (acceptedCount < requestedTotal)
                NotifyYardCapacity(settlement, requestedTotal);

            selected = accepted;

            bool hasRegularTroops = selected.Any(entry =>
                entry.Key != null &&
                entry.Value > 0 &&
                !entry.Key.IsHero);

            if (hasRegularTroops &&
                GetReferenceSlaveTroop(settlement.Culture) == null)
            {
                Notify(T(
                    "SSP_SLAVE_CULTURE_TROOP_MISSING",
                    "The slave unit for this settlement's culture is not registered."));
                return;
            }

            int totalEnslaved = 0;

            HashSet<string> processedHeroIds =
                new HashSet<string>(StringComparer.Ordinal);

            foreach (KeyValuePair<CharacterObject, int> entry in selected)
            {
                CharacterObject character = entry.Key;
                int requestedCount = entry.Value;

                if (character == null || requestedCount <= 0)
                    continue;

                if (character.IsHero)
                {
                    Hero hero = character.HeroObject;

                    if (hero == null || !hero.IsAlive)
                        continue;

                    if (!processedHeroIds.Add(hero.StringId))
                        continue;

                    int actualCount = RemoveFromPrisonerSources(
                        settlement,
                        character,
                        1);

                    if (actualCount <= 0)
                        continue;

                    List<SlaveRecord> existingRecords = _slaves
                        .Where(record =>
                            record != null &&
                            record.Status == SlaveRecord.WorkingStatus &&
                            (record.HeroId == hero.StringId ||
                             record.SourceTroopId == character.StringId))
                        .ToList();

                    if (existingRecords.Count > 0)
                    {
                        for (int i = 1; i < existingRecords.Count; i++)
                            _slaves.Remove(existingRecords[i]);

                        // يصلح أيضًا حالة سجل قديم بقي لورده مجهزًا.
                        ConfiscateHeroEquipment(hero);
                        continue;
                    }

                    SlaveRecord heroRecord =
                        CreateSlaveRecord(character, settlement.StringId);

                    if (heroRecord == null)
                    {
                        MobileParty.MainParty.PrisonRoster.AddToCounts(
                            character,
                            1);
                        continue;
                    }

                    _slaves.Add(heroRecord);

                    // يصادر معدات المعركة والمدني بعد نجاح تسجيل استعباده.
                    ConfiscateHeroEquipment(hero);

                    ApplyEnslavedLordReputationPenalty(hero);
                    totalEnslaved++;
                    continue;
                }

                // حماية إضافية قبل معالجة الجندي العادي.
                if (IsGeneratedSlaveTroop(character) ||
                    !IsEligiblePlayerSoldier(character))
                {
                    continue;
                }

                int regularCount = RemoveFromPrisonerSources(
                    settlement,
                    character,
                    requestedCount);

                for (int i = 0; i < regularCount; i++)
                {
                    SlaveRecord record =
                        CreateSlaveRecord(character, settlement.StringId);

                    if (record != null)
                    {
                        _slaves.Add(record);
                        totalEnslaved++;
                    }
                    else
                    {
                        // لا نخسر الجندي إذا تعذّر إنشاء سجل العبد الثقافي.
                        MobileParty.MainParty.PrisonRoster.AddToCounts(
                            character,
                            1);
                    }
                }
            }

            if (totalEnslaved > 0)
            {
                TextObject message = T(
                    "SSP_ENSLAVED_COUNT",
                    "{COUNT} selected prisoner(s) were added to the yard in {SETTLEMENT}.");

                message.SetTextVariable("COUNT", totalEnslaved);
                message.SetTextVariable("SETTLEMENT", settlement.Name);
                Notify(message);
            }
            else
            {
                Notify(T(
                    "SSP_PRISONERS_UNAVAILABLE",
                    "The selected prisoners were no longer available."));
            }
        }
        private void ApplyEnslavedLordReputationPenalty(Hero enslavedLord)
        {
            Kingdom originalKingdom =
                enslavedLord != null && enslavedLord.Clan != null
                    ? enslavedLord.Clan.Kingdom
                    : null;

            ApplyEnslavedLordReputationPenalty(
                enslavedLord,
                originalKingdom);
        }

        private void ApplyEnslavedLordReputationPenalty(
            Hero enslavedLord,
            Kingdom relationKingdom)
        {
            if (enslavedLord == null ||
                !enslavedLord.IsAlive ||
                relationKingdom == null ||
                string.IsNullOrEmpty(relationKingdom.StringId))
            {
                return;
            }

            string kingdomId = relationKingdom.StringId;

            foreach (Hero otherHero in Hero.AllAliveHeroes)
            {
                if (otherHero == null ||
                    !otherHero.IsAlive ||
                    otherHero == enslavedLord ||
                    otherHero.Clan == null ||
                    otherHero.Clan.Kingdom == null ||
                    otherHero.Clan.Kingdom.StringId != kingdomId)
                {
                    continue;
                }

                try
                {
                    ChangeRelationAction.ApplyRelationChangeBetweenHeroes(
                        enslavedLord,
                        otherHero,
                        GetRankRelationPenalty(enslavedLord),
                        false);
                }
                catch
                {
                    // فشل تعديل علاقة واحدة لا ينبغي أن يوقف استعباد اللورد أو تجنيده.
                }
            }
        }
        private static int RemoveFromPrisonerSources(
            Settlement settlement,
            CharacterObject character,
            int requestedCount)
        {
            if (settlement == null ||
                character == null ||
                requestedCount <= 0)
            {
                return 0;
            }

            if (character.IsHero)
            {
                // لا تنشئ سجلين للبطل نفسه، حتى لو بقيت نسخة قديمة
                // منه في كل من أسرى الحزب وأسرى الزنزانة.
                if (character.HeroObject == null)
                    return 0;

                bool removedAny = false;

                if (MobileParty.MainParty != null)
                {
                    TroopRoster partyPrisoners =
                        MobileParty.MainParty.PrisonRoster;

                    int partyCount =
                        partyPrisoners.GetTroopCount(character);

                    if (partyCount > 0)
                    {
                        RemoveFromRoster(
                            partyPrisoners,
                            character,
                            partyCount);

                        removedAny = true;
                    }
                }

                if (settlement.Party != null)
                {
                    TroopRoster dungeonPrisoners =
                        settlement.Party.PrisonRoster;

                    int dungeonCount =
                        dungeonPrisoners.GetTroopCount(character);

                    if (dungeonCount > 0)
                    {
                        RemoveFromRoster(
                            dungeonPrisoners,
                            character,
                            dungeonCount);

                        removedAny = true;
                    }
                }

                // تُحسب شخصية اللورد مرة واحدة مهما كان عدد النسخ القديمة.
                return removedAny ? 1 : 0;
            }

            int removed = 0;
            int remaining = requestedCount;

            if (MobileParty.MainParty != null && remaining > 0)
            {
                int fromParty = RemoveFromRoster(
                    MobileParty.MainParty.PrisonRoster,
                    character,
                    remaining);

                removed += fromParty;
                remaining -= fromParty;
            }

            if (settlement.Party != null && remaining > 0)
            {
                int fromDungeon = RemoveFromRoster(
                    settlement.Party.PrisonRoster,
                    character,
                    remaining);

                removed += fromDungeon;
            }

            return removed;
        }

        private TroopRoster BuildAvailablePrisonerRoster(
            Settlement settlement,
            bool heroesOnly)
        {
            TroopRoster combined =
                TroopRoster.CreateDummyTroopRoster();

            HashSet<string> alreadyWorkingHeroIds =
                new HashSet<string>(StringComparer.Ordinal);

            foreach (SlaveRecord record in _slaves)
            {
                if (record == null ||
                    record.Status != SlaveRecord.WorkingStatus ||
                    (!record.IsHero && string.IsNullOrEmpty(record.HeroId)))
                {
                    continue;
                }

                if (!string.IsNullOrEmpty(record.HeroId))
                    alreadyWorkingHeroIds.Add(record.HeroId);

                // احتياط للسجلات القديمة التي قد لا تحتوي HeroId.
                if (record.IsHero &&
                    !string.IsNullOrEmpty(record.SourceTroopId))
                {
                    alreadyWorkingHeroIds.Add(record.SourceTroopId);
                }
            }

            if (MobileParty.MainParty != null)
            {
                AddMatchingPrisoners(
                    MobileParty.MainParty.PrisonRoster,
                    combined,
                    heroesOnly,
                    alreadyWorkingHeroIds);
            }

            if (settlement != null && settlement.Party != null)
            {
                AddMatchingPrisoners(
                    settlement.Party.PrisonRoster,
                    combined,
                    heroesOnly,
                    alreadyWorkingHeroIds);
            }

            return combined;
        }

        private static void AddMatchingPrisoners(
            TroopRoster source,
            TroopRoster destination,
            bool heroesOnly,
            HashSet<string> alreadyWorkingHeroIds)
        {
            if (source == null || destination == null)
                return;

            foreach (TroopRosterElement element in source.GetTroopRoster())
            {
                CharacterObject character = element.Character;

                if (character == null ||
                    element.Number <= 0 ||
                    character.IsHero != heroesOnly)
                {
                    continue;
                }

                // وحدة العبد الموجودة في مخزون السوق ليست جنديًا جديدًا للاستعباد.
                if (!heroesOnly && IsGeneratedSlaveTroop(character))
                    continue;

                if (character.IsHero)
                {
                    Hero hero = character.HeroObject;


                    if (hero == null ||
                        !hero.IsAlive ||
                        !hero.IsPrisoner)
                    {
                        continue;
                    }

                    if (alreadyWorkingHeroIds != null &&
                        (alreadyWorkingHeroIds.Contains(hero.StringId) ||
                         alreadyWorkingHeroIds.Contains(character.StringId)))
                    {
                        continue;
                    }

                    if (destination.GetTroopCount(character) > 0)
                        continue;

                    destination.AddToCounts(character, 1);
                    continue;
                }

                if (!IsEligiblePlayerSoldier(character))
                    continue;

                destination.AddToCounts(character, element.Number);
            }
        }
        private bool HasAvailablePrisoners(
            Settlement settlement,
            bool heroesOnly)
        {
            return BuildAvailablePrisonerRoster(settlement, heroesOnly)
                .TotalManCount > 0;
        }

        private TroopRoster BuildSlavePreview(string settlementId)
        {
            TroopRoster roster =
                TroopRoster.CreateDummyTroopRoster();

            foreach (SlaveRecord slave in GetWorkers(settlementId))
            {
                if (slave == null ||
                    string.IsNullOrWhiteSpace(slave.SourceTroopId))
                {
                    continue;
                }

                CharacterObject character =
                    CharacterObject.Find(slave.SourceTroopId);

                // هذه الشاشة للجنود العاديين؛ لا تضع Hero داخل MemberRoster وهمي.
                if (character != null && !character.IsHero)
                    roster.AddToCounts(character, 1);
            }

            return roster;
        }
        private static TroopRoster CreatePartyScreenRoster(
    TroopRoster source,
    out int omittedHeroCount,
    bool includeHeroes = false)
        {
            TroopRoster result =
                TroopRoster.CreateDummyTroopRoster();

            omittedHeroCount = 0;

            if (source == null)
                return result;

            foreach (TroopRosterElement element in source.GetTroopRoster())
            {
                if (element.Character == null || element.Number <= 0)
                    continue;

                if (element.Character.IsHero && !includeHeroes)
                {
                    omittedHeroCount += element.Number;
                    continue;
                }

                result.AddToCounts(
                    element.Character,
                    element.Number);
            }

            return result;
        }
        private static Dictionary<CharacterObject, int> GetMovedCounts(
            TroopRoster originalLeftRoster,
            TroopRoster finalLeftRoster)
        {
            Dictionary<CharacterObject, int> moved =
                new Dictionary<CharacterObject, int>();

            foreach (TroopRosterElement original
                     in originalLeftRoster.GetTroopRoster())
            {
                if (original.Character == null)
                    continue;

                int remaining =
                    finalLeftRoster.GetTroopCount(original.Character);

                int movedCount = original.Number - remaining;

                if (movedCount > 0)
                    moved[original.Character] = movedCount;
            }

            return moved;
        }

        private static int RemoveFromRoster(
            TroopRoster roster,
            CharacterObject character,
            int requestedCount)
        {
            if (roster == null ||
                character == null ||
                requestedCount <= 0)
            {
                return 0;
            }

            int available = roster.GetTroopCount(character);
            int toRemove = Math.Min(available, requestedCount);

            if (toRemove > 0)
                roster.AddToCounts(character, -toRemove);

            return toRemove;
        }

        private static SlaveRecord CreateSlaveRecord(
            CharacterObject character,
            string settlementId)
        {
            if (character == null)
                return null;

            Hero hero = character.HeroObject;
            bool isHero = character.IsHero || hero != null;

            if (isHero && hero == null)
                return null;

            CharacterObject slaveCharacter = character;

            if (!isHero)
            {
                if (!IsEligiblePlayerSoldier(character))
                    return null;

                Settlement settlement =
                    string.IsNullOrEmpty(settlementId)
                        ? null
                        : Settlement.Find(settlementId);

                CultureObject settlementCulture =
                    settlement != null
                        ? settlement.Culture
                        : null;

                slaveCharacter =
                    GetMarketSlaveTroop(settlementCulture);

                if (slaveCharacter == null)
                    return null;
            }

            string displayName;

            if (isHero)
            {
                displayName = hero.Name.ToString();
            }
            else if (slaveCharacter.Name != null)
            {
                displayName = slaveCharacter.Name.ToString();
            }
            else
            {
                displayName = slaveCharacter.StringId ?? string.Empty;
            }

            return new SlaveRecord
            {
                Id = Guid.NewGuid().ToString("N"),
                DisplayName = displayName,
                SourceTroopId = slaveCharacter.StringId,
                HeroId = isHero
                    ? hero.StringId
                    : string.Empty,
                CultureId = slaveCharacter.Culture != null
                    ? slaveCharacter.Culture.StringId
                    : string.Empty,
                SettlementId = settlementId,
                Status = SlaveRecord.WorkingStatus,
                IsHero = isHero,
                Spirit = 20f,
                Fear = 40f,
                Loyalty = 10f
            };
        }
        private void ShowYardCapacityInfo(MenuCallbackArgs args)
        {
            Settlement settlement = GetCurrentOwnedSettlement();
            if (settlement == null)
                return;

            int current = GetYardOccupancy(settlement);
            int maximum = GetYardCapacity(settlement);
            int remaining = GetYardCapacityRemaining(settlement);
            TextObject message = T(
                "SSP_YARD_CAPACITY_DETAILS",
                "{SETTLEMENT} slave yard: {CURRENT}/{MAXIMUM}. Free space: {REMAINING}.");
            message.SetTextVariable("SETTLEMENT", settlement.Name);
            message.SetTextVariable("CURRENT", current);
            message.SetTextVariable("MAXIMUM", maximum);
            message.SetTextVariable("REMAINING", remaining);
            InformationManager.ShowInquiry(new InquiryData(
                L("SSP_OPT_YARD_CAPACITY", "Slave yard capacity"),
                message.ToString(), true, false,
                L("SSP_OK", "OK"), string.Empty, null, null));
        }

        private void ShowReport(MenuCallbackArgs args)
        {
            Settlement settlement = GetCurrentOwnedSettlement();

            if (settlement != null)
                ShowYardWindow(settlement);
        }

        private void ShowYardWindow(Settlement settlement)
        {
            List<SlaveRecord> workers =
                GetWorkers(settlement.StringId);

            StringBuilder body = new StringBuilder();

            TextObject capacity = T(
                "SSP_YARD_CAPACITY_STATUS",
                "Yard capacity: {CURRENT}/{MAXIMUM}");
            capacity.SetTextVariable("CURRENT", GetYardOccupancy(settlement));
            capacity.SetTextVariable("MAXIMUM", GetYardCapacity(settlement));
            body.AppendLine(capacity.ToString());

            if (workers.Count == 0)
            {
                body.AppendLine(L(
                    "SSP_REPORT_EMPTY",
                    "There are no working slaves in this yard."));
            }
            else
            {
                TextObject count = T(
                    "SSP_REPORT_COUNT",
                    "Workers: {COUNT}");

                count.SetTextVariable("COUNT", workers.Count);
                body.AppendLine(count.ToString());

                long totalSavings = workers.Sum(
                    slave => (long)Math.Max(0, slave.FreedomSavings));

                TextObject savings = T(
                    "SSP_REPORT_TOTAL_SAVINGS",
                    "Saved toward freedom: {VALUE} denars");

                savings.SetTextVariable(
                    "VALUE",
                    totalSavings.ToString(CultureInfo.InvariantCulture));

                body.AppendLine(savings.ToString());

                TextObject spirit = T(
                    "SSP_REPORT_SPIRIT",
                    "Average Spirit: {VALUE}/100");

                spirit.SetTextVariable(
                    "VALUE",
                    (int)workers.Average(slave => slave.Spirit));

                body.AppendLine(spirit.ToString());

                TextObject fear = T(
                    "SSP_REPORT_FEAR",
                    "Average Fear: {VALUE}/100");

                fear.SetTextVariable(
                    "VALUE",
                    (int)workers.Average(slave => slave.Fear));

                body.AppendLine(fear.ToString());

                TextObject loyalty = T(
                    "SSP_REPORT_LOYALTY",
                    "Average Loyalty: {VALUE}/100");

                loyalty.SetTextVariable(
                    "VALUE",
                    (int)workers.Average(slave => slave.Loyalty));

                body.AppendLine(loyalty.ToString());

                body.AppendLine();
                body.AppendLine(L(
                    "SSP_REPORT_RECORDS",
                    "Individual records:"));

                foreach (SlaveRecord slave in workers.Take(10))
                {
                    string name = string.IsNullOrEmpty(slave.DisplayName)
                        ? slave.SourceTroopId
                        : slave.DisplayName;

                    TextObject row = T(
                        "SSP_REPORT_ROW",
                        "{NAME} | Spirit {SPIRIT} | Fear {FEAR} | Loyalty {LOYALTY} | Saved {SAVINGS} denars");

                    row.SetTextVariable("NAME", name);
                    row.SetTextVariable("SPIRIT", slave.Spirit);
                    row.SetTextVariable("FEAR", slave.Fear);
                    row.SetTextVariable("LOYALTY", slave.Loyalty);
                    row.SetTextVariable(
                        "SAVINGS",
                        Math.Max(0, slave.FreedomSavings));

                    body.AppendLine(row.ToString());
                }
            }

            TextObject title = T(
                "SSP_REPORT_TITLE",
                "Slave Yard Report - {SETTLEMENT}");

            title.SetTextVariable("SETTLEMENT", settlement.Name);

            InformationManager.ShowInquiry(
                new InquiryData(
                    title.ToString(),
                    body.ToString(),
                    true,
                    false,
                    L("SSP_CLOSE", "Close"),
                    string.Empty,
                    () => { },
                    null),
                true);
        }
        private const int NpcTraderMaxActiveCaravans = 10;
        private const int NpcTraderMaxCargoPerCaravan = 8;

        private Dictionary<CharacterObject, int>
            BuildAutonomousTraderCargo(
                TroopRoster sourceRoster,
                CultureObject culture)
        {
            Dictionary<CharacterObject, int> cargo =
                new Dictionary<CharacterObject, int>();

            if (sourceRoster == null ||
                culture == null)
            {
                return cargo;
            }

            int remainingCapacity = NpcTraderMaxCargoPerCaravan;

            // الحمولة تشمل الرجال/النساء/الأطفال المتاحين، بسقف القافلة.
            foreach (CharacterObject slaveTroop in
                     GetAllMarketSlaveTroops(culture))
            {
                if (remainingCapacity <= 0)
                    break;

                if (!IsNpcMarketRestockCandidate(
                        slaveTroop,
                        culture))
                {
                    continue;
                }

                int availableCount =
                    sourceRoster.GetTroopCount(slaveTroop);

                if (availableCount <= 0)
                    continue;

                int maximumCount = Math.Min(
                    remainingCapacity,
                    availableCount);

                int wantedCount = _random.Next(
                    1,
                    maximumCount + 1);

                cargo.Add(slaveTroop, wantedCount);
                remainingCapacity -= wantedCount;
            }

            return cargo;
        }

        private void StartAutonomousSlaveTrader(
            Settlement source,
            Settlement destination,
            Dictionary<CharacterObject, int> cargo)
        {
            if (source == null ||
                source.Party == null ||
                source.OwnerClan == null ||
                source.OwnerClan.Kingdom == null ||
                source.Culture == null ||
                destination == null ||
                destination.Party == null ||
                destination.OwnerClan == null ||
                destination.OwnerClan.Kingdom == null ||
                cargo == null ||
                cargo.Count == 0)
            {
                return;
            }

            Kingdom sourceKingdom = source.OwnerClan.Kingdom;
            Kingdom destinationKingdom = destination.OwnerClan.Kingdom;

            if (sourceKingdom.StringId == destinationKingdom.StringId ||
                FactionManager.IsAtWarAgainstFaction(
                    sourceKingdom,
                    destinationKingdom))
            {
                return;
            }

            if (cargo.Any(entry =>
                    entry.Key == null || entry.Value <= 0))
            {
                return;
            }

            List<TransportFormationOption> formations =
                BuildTransportFormations(source.Culture);

            if (formations.Count == 0)
                return;

            TransportFormationOption formation =
                formations[_random.Next(formations.Count)];

            if (formation.GuardTroop == null)
                return;

            CharacterObject captainTemplate = formation.GuardTroop;

            Hero captain = HeroCreator.CreateSpecialHero(
                captainTemplate,
                source,
                source.OwnerClan,
                source.OwnerClan,
                30);

            if (captain == null)
                return;

            string carrierMountId;
            string carrierHarnessId;

            GetCarrierMapVisualIds(
                captainTemplate,
                out carrierMountId,
                out carrierHarnessId);

            MobileParty carrier = null;

            try
            {
                carrier =
                    CustomPartyComponent.CreateCustomPartyWithTroopRoster(
                        source.GatePosition,
                        3f,
                        source,
                        T(
                            "SSP_NPC_SLAVE_TRADER_PARTY",
                            "Slave Trader's Caravan"),
                        source.OwnerClan,
                        TroopRoster.CreateDummyTroopRoster(),
                        TroopRoster.CreateDummyTroopRoster(),
                        captain,
                        carrierMountId,
                        carrierHarnessId,
                        0f,
                        false);

                if (carrier == null)
                {
                    throw new InvalidOperationException(
                        "The autonomous trader party could not be created.");
                }

                if (captain.PartyBelongedTo != carrier)
                {
                    AddHeroToPartyAction.Apply(
                        captain,
                        carrier,
                        false);
                }

                carrier.PartyComponent.ChangePartyLeader(captain);

                int expectedCount = cargo.Values.Sum();

                int movedCount = MoveSelectedNpcPrisoners(
                    source.Party.PrisonRoster,
                    carrier.Party,
                    cargo,
                    true
                    );



                if (movedCount != expectedCount)
                {
                    throw new InvalidOperationException(
                        "The trader could not load all selected captives.");
                }

                if (!AddTransportFormationAndFood(carrier, formation))
                {
                    throw new InvalidOperationException(
                        "The escort or its food could not be added.");
                }

                SetTransportPartyDestination(
                    carrier,
                    destination);

                _npcTransportOrders.Add(new NpcTransportOrder
                {
                    PartyId = carrier.StringId,
                    SellerSettlementId = source.StringId,
                    DestinationSettlementId = destination.StringId,
                    CaptainHeroId = captain.StringId,
                    Phase = NpcTransportPhase.Outbound,
                    PurchasePrice = 0,
                    TransportFee = 0,
                    TotalCaptives = expectedCount,
                    IsAutonomousTrader = true,
                    IsYardTransfer = false,
                    OriginKingdomId = sourceKingdom.StringId
                });
            }
            catch (Exception)
            {
                if (carrier != null)
                {
                    if (source.Party != null)
                    {
                        MoveAllNpcPrisoners(
                            carrier.PrisonRoster,
                            source.Party);
                    }
                    SlaveCarrierSpeedFloorPatch.Unregister(carrier);
                    DestroyPartyAction.Apply(null, carrier);
                }

                RemoveTemporaryCarrierHero(
                    captain.StringId,
                    carrier != null
                        ? carrier.StringId
                        : string.Empty);
            }
        }
        private bool TryRedirectAutonomousTrader(
            NpcTransportOrder order,
            MobileParty carrier,
            Settlement failedDestination)
        {
            if (order == null ||
                carrier == null ||
                carrier.Party == null)
            {
                return false;
            }

            Kingdom originKingdom =
                carrier.Party.MapFaction as Kingdom;

            if (originKingdom == null)
            {
                Settlement seller =
                    Settlement.Find(order.SellerSettlementId);

                if (seller != null && seller.OwnerClan != null)
                    originKingdom = seller.OwnerClan.Kingdom;
            }

            if (originKingdom == null)
                return false;

            string failedId = failedDestination != null
                ? failedDestination.StringId
                : order.DestinationSettlementId;

            Settlement origin = failedDestination != null
                ? failedDestination
                : Settlement.Find(order.DestinationSettlementId);

            List<Settlement> alternatives = Settlement.All
                .Where(settlement =>
                {
                    if (settlement == null ||
                        settlement.StringId == failedId ||
                        !IsMarketSettlement(settlement) ||
                        settlement.Party == null ||
                        settlement.OwnerClan == null ||
                        settlement.OwnerClan.Kingdom == null)
                    {
                        return false;
                    }

                    Kingdom destinationKingdom =
                        settlement.OwnerClan.Kingdom;

                    return destinationKingdom.StringId !=
                               originKingdom.StringId &&
                           !FactionManager.IsAtWarAgainstFaction(
                               originKingdom,
                               destinationKingdom);
                })
                .OrderBy(settlement =>
                    origin == null
                        ? 0f
                        : GetSettlementDistanceSquared(origin, settlement))
                .ToList();

            if (alternatives.Count == 0)
                return false;

            Settlement next = alternatives[0];

            order.DestinationSettlementId = next.StringId;
            order.PendingDeliveryAtDestination = false;
            order.DeliveryRetryCount = 0;

            if (string.IsNullOrEmpty(order.OriginKingdomId))
                order.OriginKingdomId = originKingdom.StringId;

            SetTransportPartyDestination(carrier, next);

            return true;
        }
        private void TryStartAutonomousSlaveTrader(
            Settlement source)
        {
            if (!IsMarketSettlement(source) ||
                source.Party == null ||
                source.OwnerClan == null ||
                source.OwnerClan.Kingdom == null ||
                source.Culture == null ||
                GetReferenceSlaveTroop(source.Culture) == null)
            {
                return;
            }

            // لا تسحب أسرى من مستوطنة اللاعب لتشغيل تجارة NPC.
            if (Clan.PlayerClan != null &&
                source.OwnerClan == Clan.PlayerClan)
            {
                return;
            }

            Kingdom sourceKingdom =
                source.OwnerClan.Kingdom;

            string sourceKingdomId =
                sourceKingdom.StringId;

            if (CountActiveAutonomousTradersForKingdom(
                    sourceKingdomId) >=
                NpcTraderMaxActiveCaravans)
            {
                return;
            }

            if (_npcTransportOrders.Any(order =>
                    order != null &&
                    order.IsAutonomousTrader &&
                    order.SellerSettlementId == source.StringId))
            {
                return;
            }

            EnsureNpcMarketStock(source);

            Dictionary<CharacterObject, int> cargo =
                BuildAutonomousTraderCargo(
                    source.Party.PrisonRoster,
                    source.Culture);

            if (cargo.Count == 0)
                return;

            List<Settlement> destinations =
                Settlement.All
                    .Where(settlement =>
                    {
                        if (settlement == null ||
                            settlement.StringId == source.StringId ||
                            !IsMarketSettlement(settlement) ||
                            settlement.Party == null ||
                            settlement.OwnerClan == null)
                        {
                            return false;
                        }

                        Kingdom destinationKingdom =
                            settlement.OwnerClan.Kingdom;

                        return destinationKingdom != null &&
                               destinationKingdom.StringId !=
                                   sourceKingdomId &&
                               !FactionManager.IsAtWarAgainstFaction(
                                   sourceKingdom,
                                   destinationKingdom);
                    })
                    .OrderBy(settlement =>
                        GetSettlementDistanceSquared(
                            source,
                            settlement))
                    .ToList();

            if (destinations.Count == 0)
                return;

            int choiceCount =
                Math.Min(5, destinations.Count);

            Settlement destination =
                destinations[_random.Next(choiceCount)];

            StartAutonomousSlaveTrader(
                source,
                destination,
                cargo);
        }
        private void OnDailyTickSettlement(Settlement settlement)
        {
            if (settlement == null)
                return;

            TryCompletePendingNpcTransportDeliveries(settlement);
            TryCompletePendingNpcTransportRefunds(settlement);
            TryStartAutonomousSlaveTrader(settlement);

            // هذا لمخزون سوق الـNPC فقط، وليس لإضافة عبيد إلى ساحات اللاعب.
            EnsureNpcMarketStock(settlement);

            if (Clan.PlayerClan == null)
                return;

            List<SlaveRecord> workers =
                GetWorkers(settlement.StringId);

            if (settlement.OwnerClan != Clan.PlayerClan)
            {
                if (workers.Count > 0)
                {
                    int liberatedCount = workers.Count;

                    _slaves.RemoveAll(
                        record =>
                            record.SettlementId == settlement.StringId &&
                            record.Status == SlaveRecord.WorkingStatus);

                    TextObject freed = T(
                        "SSP_WORKERS_FREED",
                        "{COUNT} worker(s) were freed after {SETTLEMENT} changed hands.");

                    freed.SetTextVariable("COUNT", liberatedCount);
                    freed.SetTextVariable("SETTLEMENT", settlement.Name);
                    Notify(freed);
                }

                return;
            }

            if (workers.Count == 0)
                return;

            int count = workers.Count;
            float foodCost = count * 0.05f;

            bool hasFood =
                settlement.Town == null ||
                settlement.Town.FoodStocks >= foodCost;

            UpdateDailyStats(workers, hasFood);
            float workEfficiency = GetWorkEfficiency(workers);

            if ((settlement.IsTown || settlement.IsCastle) &&
                settlement.Town != null)
            {
                settlement.Town.FoodStocks = Math.Max(
                    0f,
                    settlement.Town.FoodStocks - foodCost);

                if (settlement.Town.CurrentBuilding != null)
                {
                    settlement.Town.CurrentBuilding.BuildingProgress +=
                        count * 2f * workEfficiency;
                }
            }

            if (settlement.IsVillage &&
                settlement.Village != null)
            {
                settlement.Village.Hearth +=
                    count * 0.1f * workEfficiency;
            }

            // لا تدفع GiveGoldAction هنا؛ الدخل يضاف من تصحيح التمويل.
            ApplyRandomDeaths(settlement, count);

            // الأجور تُحسب بعد معالجة موت العامل في هذا اليوم.
            ProcessSlaveWagesAndFreedomPurchases(workers);
        }

        private void ProcessSlaveWagesAndFreedomPurchases(
            IList<SlaveRecord> workers)
        {
            if (workers == null)
                return;

            foreach (SlaveRecord slave in workers.ToList())
            {
                if (slave == null || !_slaves.Contains(slave))
                    continue;

                int dailyWage = GetDailySlaveWage(slave);

                if (dailyWage > 0)
                {
                    long savings =
                        (long)Math.Max(0, slave.FreedomSavings) + dailyWage;

                    slave.FreedomSavings = (int)Math.Min(
                        savings,
                        (long)int.MaxValue);
                }

                if (!_allowSlaveFreedomPurchases)
                {
                    // اختيار عشوائي شامل للنهايتين: 0.1 إلى 0.5 يوميًا.
                    float loyaltyLoss = _random.Next(1, 6) / 10f;
                    slave.Loyalty = ClampStat(slave.Loyalty - loyaltyLoss);
                    continue;
                }

                CharacterObject character = GetSlaveCharacter(slave);

                if (character == null)
                    continue;

                int freedomPrice = GetMarketValue(character);

                if (freedomPrice <= 0 ||
                    slave.FreedomSavings < freedomPrice)
                {
                    continue;
                }

                if (!TryReleaseSlaveFromYard(slave))
                    continue;

                _slaves.Remove(slave);

                TextObject message = T(
                    "SSP_SLAVE_FREEDOM_RELEASED",
                    "{NAME} saved enough to buy their freedom ({PRICE} denars).");

                message.SetTextVariable(
                    "NAME",
                    string.IsNullOrEmpty(slave.DisplayName)
                        ? character.Name.ToString()
                        : slave.DisplayName);

                message.SetTextVariable("PRICE", freedomPrice);
                Notify(message);
            }
        }

        private static int GetDailySlaveWage(SlaveRecord slave)
        {
            if (slave == null)
                return 0;

            CharacterObject character = GetSlaveCharacter(slave);

            if (slave.IsHero ||
                (character != null && character.IsHero))
            {
                return 5;
            }

            if (character == null)
                return 0;

            // Tier 1 = 1، Tier 2 = 2، وهكذا. Tier 0 له حد أدنى 1.
            return Math.Max(1, character.Tier);
        }

        private static CharacterObject GetSlaveCharacter(SlaveRecord slave)
        {
            if (slave == null)
                return null;

            CharacterObject character =
                CharacterObject.Find(slave.SourceTroopId);

            if (character != null)
                return character;

            if (!string.IsNullOrEmpty(slave.HeroId))
            {
                Hero hero = Hero.FindFirst(
                    candidate =>
                        candidate != null &&
                        candidate.StringId == slave.HeroId);

                if (hero != null)
                    return hero.CharacterObject;
            }

            return null;
        }

        private bool TryReleaseSlaveFromYard(SlaveRecord slave)
        {
            if (slave == null)
                return false;

            if (!slave.IsHero)
                return true;

            Hero hero = Hero.FindFirst(
                candidate =>
                    candidate != null &&
                    candidate.StringId == slave.HeroId);

            if (hero == null || !hero.IsAlive)
                return false;

            if (!hero.IsPrisoner)
                return true;

            if (Hero.MainHero == null)
                return false;

            try
            {
                EndCaptivityAction.ApplyByReleasedByChoice(
                    hero,
                    Hero.MainHero);
            }
            catch
            {
                return false;
            }

            return !hero.IsPrisoner;
        }


        private static float GetSettlementDistanceSquared(
            Settlement first,
            Settlement second)
        {
            if (first == null || second == null)
                return float.MaxValue;

            return first.Position.DistanceSquared(second.Position);
        }
        private static void UpdateDailyStats(
            List<SlaveRecord> workers,
            bool hasFood)
        {
            foreach (SlaveRecord slave in workers)
            {
                int spiritChange = hasFood ? 1 : -4;
                int fearChange = hasFood ? -1 : 2;
                int loyaltyChange = hasFood ? 1 : -3;

                if (slave.Fear >= 75)
                {
                    spiritChange -= 1;
                    loyaltyChange -= 2;
                }
                else if (slave.Fear <= 25 && slave.Spirit >= 60)
                {
                    loyaltyChange += 1;
                }

                slave.Spirit = ClampStat(slave.Spirit + spiritChange);
                slave.Fear = ClampStat(slave.Fear + fearChange);
                slave.Loyalty = ClampStat(slave.Loyalty + loyaltyChange);
            }
        }

        private static float ClampStat(float value)
        {
            return Math.Max(0f, Math.Min(100f, value));
        }

        private static float GetWorkEfficiency(
            IList<SlaveRecord> workers)
        {
            if (workers == null || workers.Count == 0)
                return 1f;

            float spirit = (float)workers.Average(s => s.Spirit);
            float fear = (float)workers.Average(s => s.Fear);
            float loyalty = (float)workers.Average(s => s.Loyalty);

            float efficiency =
                1f +
                (spirit - 50f) * 0.002f +
                (loyalty - 50f) * 0.001f -
                Math.Max(0f, fear - 50f) * 0.002f;

            return Math.Max(0.5f, Math.Min(1.25f, efficiency));
        }

        private void ApplyRandomDeaths(
            Settlement settlement,
            int currentPopulation)
        {
            if (settlement == null || currentPopulation <= 0)
                return;

            List<SlaveRecord> workers =
                GetWorkers(settlement.StringId);

            if (workers.Count == 0)
                return;

            float averageSpirit =
                (float)workers.Average(s => s.Spirit);
            float averageLoyalty =
                (float)workers.Average(s => s.Loyalty);
            float averageFear =
                (float)workers.Average(s => s.Fear);

            double deathChance = 0.001d;
            deathChance +=
                Math.Max(0f, 30f - averageSpirit) * 0.00025d;
            deathChance +=
                Math.Max(0f, 20f - averageLoyalty) * 0.00025d;
            deathChance +=
                Math.Max(0f, averageFear - 80f) * 0.00015d;
            deathChance = Math.Min(deathChance, 0.02d);

            if (_random.NextDouble() >= deathChance)
                return;

            SlaveRecord victim = workers[_random.Next(workers.Count)];
            _slaves.Remove(victim);

            TextObject message = T(
                "SSP_WORKER_DIED",
                "1 worker died in {SETTLEMENT}. Remaining: {COUNT}.");
            message.SetTextVariable("SETTLEMENT", settlement.Name);
            message.SetTextVariable(
                "COUNT",
                GetWorkers(settlement.StringId).Count);
            Notify(message);
        }

        internal void AddSlaveYardIncome(
            Clan clan,
            ref ExplainedNumber goldChange)
        {
            if (clan == null || clan != Clan.PlayerClan)
                return;

            IEnumerable<IGrouping<string, SlaveRecord>> groups = _slaves
                .Where(s => s.Status == SlaveRecord.WorkingStatus)
                .GroupBy(s => s.SettlementId);

            foreach (IGrouping<string, SlaveRecord> group in groups)
            {
                if (string.IsNullOrEmpty(group.Key))
                    continue;

                Settlement settlement = Settlement.Find(group.Key);

                if (settlement == null ||
                    settlement.OwnerClan != clan)
                {
                    continue;
                }

                List<SlaveRecord> groupWorkers = group.ToList();

                float dailyIncome =
                    groupWorkers.Count *
                    GetGoldPerSlave(settlement) *
                    GetWorkEfficiency(groupWorkers);

                if (dailyIncome <= 0f)
                    continue;

                TextObject explanation = T(
                    "SSP_INCOME_LABEL",
                    "Slave Yard Income - {SETTLEMENT}");
                explanation.SetTextVariable(
                    "SETTLEMENT",
                    settlement.Name);

                goldChange.Add(dailyIncome, explanation, null);
            }
        }

        private static int GetGoldPerSlave(Settlement settlement)
        {
            if (settlement.IsTown)
                return 3;

            if (settlement.IsCastle)
                return 2;

            if (settlement.IsVillage)
                return 1;

            return 0;
        }

        private Settlement GetCurrentOwnedSettlement()
        {
            Settlement settlement = Settlement.CurrentSettlement;

            if (settlement == null ||
                Clan.PlayerClan == null ||
                settlement.OwnerClan != Clan.PlayerClan)
            {
                return null;
            }

            if (!settlement.IsTown &&
                !settlement.IsCastle &&
                !settlement.IsVillage)
            {
                return null;
            }

            return settlement;
        }

        private int GetYardCapacity(Settlement settlement)
        {
            if (settlement == null)
                return 0;

            if (settlement.IsVillage)
                return 10;

            int minimum;
            int maximum;
            if (settlement.IsTown)
            {
                minimum = 30;
                maximum = 250;
            }
            else if (settlement.IsCastle)
            {
                minimum = 25;
                maximum = 120;
            }
            else
            {
                return 0;
            }

            float prosperityProgress = settlement.Town != null
                ? Clamp01(settlement.Town.Prosperity / 10000f)
                : 0f;
            int buildingLevels = GetCompletedBuildingLevels(settlement);
            float development = prosperityProgress;

            // When building data is available, prosperity and completed
            // building levels contribute equally to settlement development.
            if (buildingLevels >= 0)
            {
                float buildingProgress = Clamp01(buildingLevels / 30f);
                development = (prosperityProgress + buildingProgress) * 0.5f;
            }

            int capacity = minimum + (int)Math.Round(
                (maximum - minimum) * development,
                MidpointRounding.AwayFromZero);
            return Math.Max(minimum, Math.Min(maximum, capacity));
        }

        private static float Clamp01(float value)
        {
            return Math.Max(0f, Math.Min(1f, value));
        }

        private static int GetCompletedBuildingLevels(Settlement settlement)
        {
            if (settlement == null || settlement.Town == null)
                return -1;

            try
            {
                const BindingFlags flags =
                    BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
                PropertyInfo buildingsProperty =
                    settlement.Town.GetType().GetProperty("Buildings", flags);
                object value = buildingsProperty != null
                    ? buildingsProperty.GetValue(settlement.Town, null)
                    : null;
                IEnumerable buildings = value as IEnumerable;
                if (buildings == null)
                    return -1;

                int total = 0;
                int buildingCount = 0;
                int levelsFound = 0;
                foreach (object building in buildings)
                {
                    if (building == null)
                        continue;

                    buildingCount++;
                    Type type = building.GetType();
                    PropertyInfo levelProperty =
                        type.GetProperty("CurrentLevel", flags) ??
                        type.GetProperty("Level", flags);
                    if (levelProperty == null)
                        continue;

                    object levelValue = levelProperty.GetValue(building, null);
                    if (levelValue != null)
                    {
                        total += Math.Max(0, Convert.ToInt32(levelValue));
                        levelsFound++;
                    }
                }

                return buildingCount > 0 && levelsFound > 0 ? total : -1;
            }
            catch
            {
                // Prosperity still provides a stable fallback if game APIs differ.
                return -1;
            }
        }

        private int GetYardOccupancy(Settlement settlement)
        {
            if (settlement == null)
                return 0;

            int current = _slaves.Count(record =>
                record != null &&
                record.SettlementId == settlement.StringId &&
                (record.Status == SlaveRecord.WorkingStatus ||
                 record.Status == SlaveRecord.ForSaleStatus));

            int inbound = _npcTransportOrders
                .Where(order =>
                    order != null &&
                    order.Phase == NpcTransportPhase.Outbound &&
                    !order.IsAutonomousTrader &&
                    order.DestinationSettlementId == settlement.StringId)
                .Sum(order => Math.Max(0, order.TotalCaptives));

            return current + inbound;
        }

        private int GetYardCapacityRemaining(Settlement settlement)
        {
            return Math.Max(
                0,
                GetYardCapacity(settlement) - GetYardOccupancy(settlement));
        }

        private void NotifyYardCapacity(Settlement settlement, int requested)
        {
            int maximum = GetYardCapacity(settlement);
            int remaining = GetYardCapacityRemaining(settlement);
            TextObject message = T(
                "SSP_YARD_CAPACITY_LIMIT",
                "This settlement's slave yard has room for {REMAINING} more worker(s) (capacity {CAPACITY}). The selected amount was {REQUESTED}.");
            message.SetTextVariable("REMAINING", remaining);
            message.SetTextVariable("CAPACITY", maximum);
            message.SetTextVariable("REQUESTED", Math.Max(0, requested));
            Notify(message);
        }

        private Dictionary<CharacterObject, int> FitSelectionToYardCapacity(
            Settlement settlement,
            Dictionary<CharacterObject, int> selected,
            out int acceptedCount)
        {
            Dictionary<CharacterObject, int> accepted =
                new Dictionary<CharacterObject, int>();
            int remaining = GetYardCapacityRemaining(settlement);
            acceptedCount = 0;

            if (selected == null || remaining <= 0)
                return accepted;

            foreach (KeyValuePair<CharacterObject, int> entry in selected)
            {
                if (entry.Key == null || entry.Value <= 0 || remaining <= 0)
                    continue;

                int acceptedForCharacter = Math.Min(entry.Value, remaining);
                accepted[entry.Key] = acceptedForCharacter;
                acceptedCount += acceptedForCharacter;
                remaining -= acceptedForCharacter;
            }

            return accepted;
        }

        private List<SlaveRecord> GetWorkers(string settlementId)
        {
            return _slaves
                .Where(s =>
                    s.Status == SlaveRecord.WorkingStatus &&
                    s.SettlementId == settlementId)
                .ToList();
        }

        private void GoBack(MenuCallbackArgs args)
        {
            GameMenu.SwitchToMenu(
                string.IsNullOrEmpty(_returnMenuId)
                    ? "town_backstreet"
                    : _returnMenuId);
        }

        private string SerializeRecords()
        {
            return string.Join(
                "\n",
                _slaves.Select(slave =>
                    Encode(slave.Id) + "|" +
                    Encode(slave.DisplayName) + "|" +
                    Encode(slave.SourceTroopId) + "|" +
                    Encode(slave.HeroId) + "|" +
                    Encode(slave.CultureId) + "|" +
                    Encode(slave.SettlementId) + "|" +
                    Encode(slave.Status) + "|" +
                    (slave.IsHero ? "1" : "0") + "|" +
                    slave.Spirit.ToString("R", CultureInfo.InvariantCulture) + "|" +
                    slave.Fear.ToString("R", CultureInfo.InvariantCulture) + "|" +
                    slave.Loyalty.ToString("R", CultureInfo.InvariantCulture) + "|" +
                    Math.Max(0, slave.FreedomSavings).ToString(
                        CultureInfo.InvariantCulture)));
        }

        private static List<SlaveRecord> DeserializeRecords(
            string payload)
        {
            List<SlaveRecord> result =
                new List<SlaveRecord>();

            if (string.IsNullOrEmpty(payload))
                return result;

            string[] lines = payload.Split(
                new[] { '\n' },
                StringSplitOptions.RemoveEmptyEntries);

            foreach (string line in lines)
            {
                try
                {
                    string[] fields = line.Split('|');

                    if (fields.Length < 11)
                        continue;

                    float spirit;
                    float fear;
                    float loyalty;
                    int freedomSavings = 0;

                    if (!float.TryParse(
                            fields[8],
                            NumberStyles.Float,
                            CultureInfo.InvariantCulture,
                            out spirit) ||
                        !float.TryParse(
                            fields[9],
                            NumberStyles.Float,
                            CultureInfo.InvariantCulture,
                            out fear) ||
                        !float.TryParse(
                            fields[10],
                            NumberStyles.Float,
                            CultureInfo.InvariantCulture,
                            out loyalty))
                    {
                        continue;
                    }
                    // الحفظ القديم كان 11 حقلًا؛ يبدأ رصيد الحرية من صفر.
                    if (fields.Length >= 12 &&
                        !int.TryParse(
                            fields[11],
                            NumberStyles.Integer,
                            CultureInfo.InvariantCulture,
                            out freedomSavings))
                    {
                        continue;
                    }

                    string status = Decode(fields[6]);

                    if (status == SlaveRecord.ForSaleStatus)
                        status = SlaveRecord.WorkingStatus;

                    result.Add(new SlaveRecord
                    {
                        Id = Decode(fields[0]),
                        DisplayName = Decode(fields[1]),
                        SourceTroopId = Decode(fields[2]),
                        HeroId = Decode(fields[3]),
                        CultureId = Decode(fields[4]),
                        SettlementId = Decode(fields[5]),
                        Status = status,
                        IsHero = fields[7] == "1",
                        Spirit = ClampStat(spirit),
                        Fear = ClampStat(fear),
                        Loyalty = ClampStat(loyalty),
                        FreedomSavings = Math.Max(0, freedomSavings)
                    });
                }
                catch
                {
                    // تجاهل السجل المحفوظ غير الصالح.
                }
            }

            return result;
        }
        private string SerializeConditionCooldowns()
        {
            return string.Join(
                "\n",
                _lastConditionsDayBySettlement.Select(pair =>
                    Encode(pair.Key) + "|" +
                    pair.Value.ToString(CultureInfo.InvariantCulture)));
        }

        private void LoadConditionCooldowns(string payload)
        {
            _lastConditionsDayBySettlement.Clear();

            if (string.IsNullOrEmpty(payload))
                return;

            string[] lines = payload.Split(
                new[] { '\n' },
                StringSplitOptions.RemoveEmptyEntries);

            foreach (string line in lines)
            {
                string[] fields = line.Split('|');
                int day;

                if (fields.Length != 2 ||
                    !int.TryParse(
                        fields[1],
                        NumberStyles.Integer,
                        CultureInfo.InvariantCulture,
                        out day))
                {
                    continue;
                }

                _lastConditionsDayBySettlement[
                    Decode(fields[0])] = day;
            }
        }

        private static TextObject T(string id, string fallback)
        {
            return new TextObject("{=" + id + "}" + fallback);
        }

        private static string L(string id, string fallback)
        {
            return T(id, fallback).ToString();
        }

        private void SetTransportPartyDestination(
            MobileParty carrier,
            Settlement destination)
        {
            if (carrier == null ||
                destination == null ||
                carrier.Ai == null)
            {
                return;
            }

            carrier.Ai.EnableAi();

            // افتح القرار فقط لحظة إصدار أمر المسار، ثم ثبّت أمر الوجهة.
            carrier.Ai.SetDoNotMakeNewDecisions(false);

            carrier.SetMoveGoToSettlement(
                destination,
                NavigationType.Default,
                false);

            carrier.Ai.SetDoNotMakeNewDecisions(true);

            _transportThreatOverrides.Remove(carrier.StringId);
            _transportRouteInitialized.Add(carrier.StringId);

            // احذف SetInitiative؛ لا تحتاجه لتثبيت الوجهة وقد يغيّر قرار الحزب.
            SlaveCarrierSpeedFloorPatch.Register(carrier);
            // TickTransportOrders، عند عدم العثور على الناقل:

        }
        private readonly HashSet<string> _pendingCarrierBattleThanks =
    new HashSet<string>(StringComparer.Ordinal);

        private string _activeCarrierBattleThanksPartyId;
        private static void GetCarrierMapVisualIds(
            CharacterObject troopTemplate,
            out string mountId,
            out string harnessId)
        {
            // نريد أن تظهر شخصية الناقل على قدميها، بلا حصان أو لجام.
            mountId = string.Empty;
            harnessId = string.Empty;
        }
        private static void Notify(TextObject text)
        {
            InformationManager.DisplayMessage(
                new InformationMessage(text.ToString()));
        }
        private List<CharacterObject> BuildNpcMarketCandidates(
            CultureObject culture)
        {
            List<CharacterObject> candidates =
                new List<CharacterObject>();

            foreach (CharacterObject slaveTroop in
                     GetAllMarketSlaveTroops(culture))
            {
                if (IsNpcMarketRestockCandidate(
                        slaveTroop,
                        culture))
                {
                    candidates.Add(slaveTroop);
                }
            }

            return candidates;
        }

        private TroopRoster BuildNpcMarketPreview(
            Settlement seller)
        {
            TroopRoster roster =
                TroopRoster.CreateDummyTroopRoster();

            if (seller == null ||
                seller.Party == null ||
                seller.Culture == null)
            {
                return roster;
            }

            EnsureNpcMarketStock(seller);

            foreach (TroopRosterElement element
                     in seller.Party.PrisonRoster.GetTroopRoster())
            {
                if (element.Character == null ||
                    element.Number <= 0 ||
                    !IsNpcMarketRestockCandidate(
                        element.Character,
                        seller.Culture))
                {
                    continue;
                }

                roster.AddToCounts(
                    element.Character,
                    element.Number);
            }

            return roster;
        }

        private void EnsureNpcMarketStock(Settlement seller)
        {
            if (!IsMarketSettlement(seller) ||
                seller.Party == null ||
                seller.Culture == null ||
                string.IsNullOrEmpty(seller.StringId))
            {
                return;
            }

            int today = GetCurrentCampaignDay();
            int lastRestockDay;

            bool hasRestockDate =
                _lastNpcMarketRestockDayBySettlement.TryGetValue(
                    seller.StringId,
                    out lastRestockDay);

            if (hasRestockDate &&
                today - lastRestockDay < NpcMarketRestockIntervalDays)
            {
                return;
            }

            List<CharacterObject> candidates =
                BuildNpcMarketCandidates(seller.Culture);

            if (candidates.Count == 0)
                return;

            // لكل فئة (رجال/نساء/أطفال) هدف مستقل حتى تظهر جميعها
            // في السوق بدل نوع واحد فقط.
            int perCategoryMinimum = Math.Max(1, NpcMarketMinimumStock / 2);
            int perCategoryMaximum = Math.Max(3, NpcMarketMaximumStock / 3);

            foreach (CharacterObject slaveTroop in candidates)
            {
                int categoryTarget = _random.Next(
                    perCategoryMinimum,
                    perCategoryMaximum + 1);

                int current =
                    seller.Party.PrisonRoster.GetTroopCount(slaveTroop);

                int missing = Math.Max(
                    0,
                    categoryTarget - current);

                if (missing > 0)
                {
                    seller.Party.PrisonRoster.AddToCounts(
                        slaveTroop,
                        missing);
                }
            }

            _lastNpcMarketRestockDayBySettlement[seller.StringId] =
                today;
        }
        private const int NpcMarketMinimumStock = 5;
        private const int NpcMarketMaximumStock = 30;
        private const int NpcMarketRestockIntervalDays = 7;
        private const string NpcMarketRestockSaveKey =
    "SlaveSystemPlus_NpcMarketRestock_V1";
        private static string Encode(string value)
        {
            return Uri.EscapeDataString(value ?? string.Empty);
        }
        private readonly Dictionary<string, int>
    _lastNpcMarketRestockDayBySettlement =
        new Dictionary<string, int>();
        private static string Decode(string value)
        {
            return Uri.UnescapeDataString(value ?? string.Empty);
        }
    }

    [HarmonyPatch(
        typeof(DefaultPersuasionModel),
        nameof(DefaultPersuasionModel.GetChances))]
    [HarmonyPatch(
    typeof(DefaultPersuasionModel),
    nameof(DefaultPersuasionModel.GetChances))]
    internal static class SlaveLeaderPersuasionChancePatch
    {
        [HarmonyPostfix]
        [HarmonyPriority(Priority.Last)]
        private static void Postfix(
            PersuasionOptionArgs optionArgs,
            ref float successChance,
            ref float critSuccessChance,
            ref float critFailChance,
            ref float failChance)
        {
            if (optionArgs == null)
                return;

            float totalSuccess;

            if (!SlaveSystemCampaignBehavior.ActiveSlavePersuasionChances
                    .TryGetValue(optionArgs, out totalSuccess))
            {
                // لا نغيّر فرص محادثات الإقناع الأخرى.
                return;
            }

            Hero player = Hero.MainHero;

            if (player == null)
                return;

            int charm = Math.Max(
                0,
                Math.Min(
                    300,
                    player.GetSkillValue(DefaultSkills.Charm)));

            int roguery = Math.Max(
                0,
                Math.Min(
                    300,
                    player.GetSkillValue(DefaultSkills.Roguery)));

            totalSuccess = Math.Max(
                0f,
                Math.Min(
                    SlaveSystemCampaignBehavior.MaxSkillPersuasionChance,
                    totalSuccess));

            float skillFactor = (charm + roguery) / 600f;
            float desiredCriticalFailure = 1f - skillFactor;

            // 20% من النجاح الكلي يُحتسب نجاحًا حرجًا.
            critSuccessChance = totalSuccess * 0.20f;
            successChance = totalSuccess - critSuccessChance;

            float remaining = 1f - totalSuccess;

            critFailChance = Math.Max(
                0f,
                Math.Min(remaining, desiredCriticalFailure));

            failChance = remaining - critFailChance;
        }
    }

    [HarmonyPatch]
    internal static class CarrierSlaveEscortMapVisualPatch
    {
        private sealed class VisualState
        {
            public MobileParty Carrier;
            public object SlaveAgentVisuals;
        }

        private static readonly object Sync = new object();

        private static readonly Dictionary<object, VisualState> Visuals =
            new Dictionary<object, VisualState>();

        [ThreadStatic]
        private static bool _creatingEscortVisual;

        [HarmonyPrepare]
        private static bool Prepare()
        {
            try
            {
                bool hasTarget = FindAddCharacterToPartyIconMethod() != null;
                if (!hasTarget)
                {
                    SlaveSystemPlus.SlaveModLog.Write(
                        "CarrierSlaveEscortMapVisualPatch skipped: AddCharacterToPartyIcon was not found.");
                }
                return hasTarget;
            }
            catch (Exception exception)
            {
                SlaveSystemPlus.SlaveModLog.Exception(
                    "CarrierSlaveEscortMapVisualPatch.Prepare",
                    exception);
                return false;
            }
        }

        private static MethodBase TargetMethod()
        {
            return FindAddCharacterToPartyIconMethod();
        }

        private static MethodInfo FindAddCharacterToPartyIconMethod()
        {
            Type partyVisualType =
                AccessTools.TypeByName("SandBox.View.Map.PartyVisual");

            if (partyVisualType == null)
            {
                return null;
            }

            return partyVisualType
                .GetMethods(
                    BindingFlags.Instance |
                    BindingFlags.Public |
                    BindingFlags.NonPublic)
                .FirstOrDefault(method =>
                    method.Name == "AddCharacterToPartyIcon" &&
                    method.GetParameters().Any(parameter =>
                    {
                        Type parameterType = parameter.ParameterType;

                        if (parameterType.IsByRef)
                        {
                            parameterType = parameterType.GetElementType();
                        }

                        return parameterType == typeof(CharacterObject);
                    }));
        }

        private static void Postfix(object __instance, object[] __args)
        {
            if (_creatingEscortVisual ||
                __instance == null ||
                __args == null)
            {
                return;
            }

            PartyBase partyBase = GetPartyBase(__instance);

            if (partyBase == null ||
                partyBase.MobileParty == null ||
                !IsCarrierName(partyBase.Name))
            {
                return;
            }

            MobileParty carrier = partyBase.MobileParty;
            CharacterObject slave = FindEscortCaptive(carrier);

            if (slave == null)
                return;

            int characterArgumentIndex = Array.FindIndex(
                __args,
                argument => argument is CharacterObject);

            if (characterArgumentIndex < 0 ||
                ReferenceEquals(__args[characterArgumentIndex], slave))
            {
                return;
            }

            MethodInfo addCharacterMethod =
                FindAddCharacterToPartyIconMethod();

            if (addCharacterMethod == null)
                return;

            RemoveForVisual(__instance);

            object carrierAgentVisuals =
                GetHumanAgentVisuals(__instance);

            if (carrierAgentVisuals == null)
                return;

            object slaveAgentVisuals = null;
            bool humanVisualWasCleared = false;
            bool oldCreatingFlag = _creatingEscortVisual;

            try
            {
                humanVisualWasCleared =
                    SetHumanAgentVisuals(__instance, null);

                if (!humanVisualWasCleared)
                    return;

                object[] escortArguments = (object[])__args.Clone();
                escortArguments[characterArgumentIndex] = slave;

                PrepareWalkingArguments(
                    addCharacterMethod,
                    escortArguments);

                _creatingEscortVisual = true;

                addCharacterMethod.Invoke(
                    __instance,
                    escortArguments);

                slaveAgentVisuals =
                    GetHumanAgentVisuals(__instance);
            }
            catch
            {
                slaveAgentVisuals = null;
            }
            finally
            {
                if (humanVisualWasCleared)
                {
                    SetHumanAgentVisuals(
                        __instance,
                        carrierAgentVisuals);
                }

                _creatingEscortVisual = oldCreatingFlag;
            }

            if (slaveAgentVisuals == null ||
                ReferenceEquals(
                    slaveAgentVisuals,
                    carrierAgentVisuals))
            {
                ResetAgentVisuals(slaveAgentVisuals);
                return;
            }

            SyncEscortFrame(__instance, slaveAgentVisuals);

            lock (Sync)
            {
                Visuals[__instance] = new VisualState
                {
                    Carrier = carrier,
                    SlaveAgentVisuals = slaveAgentVisuals
                };
            }
        }

        internal static void TickAll(float dt)
        {
            KeyValuePair<object, VisualState>[] snapshot;

            lock (Sync)
            {
                snapshot = Visuals.ToArray();
            }

            foreach (KeyValuePair<object, VisualState> entry in snapshot)
            {
                VisualState state = entry.Value;

                if (state == null ||
                    state.Carrier == null ||
                    state.SlaveAgentVisuals == null)
                {
                    RemoveForVisual(entry.Key);
                    continue;
                }

                try
                {
                    object mapAgentVisuals =
                        GetMapAgentVisuals(state.SlaveAgentVisuals);

                    if (mapAgentVisuals == null)
                        continue;

                    MethodInfo tickMethod = mapAgentVisuals
                        .GetType()
                        .GetMethods(
                            BindingFlags.Instance |
                            BindingFlags.Public |
                            BindingFlags.NonPublic)
                        .FirstOrDefault(method =>
                        {
                            if (method.Name != "Tick")
                                return false;

                            ParameterInfo[] parameters =
                                method.GetParameters();

                            return parameters.Length == 4 &&
                                   parameters[1].ParameterType == typeof(float) &&
                                   parameters[2].ParameterType == typeof(bool) &&
                                   parameters[3].ParameterType == typeof(float);
                        });

                    if (tickMethod == null)
                        continue;

                    float speed = state.Carrier.Speed;

                    tickMethod.Invoke(
                        mapAgentVisuals,
                        new object[]
                        {
                    null,
                    dt,
                    speed > 0.01f,
                    speed
                        });

                    // حدّث مكانه كل إطار كي يمشي بمحاذاة الناقل.
                    SyncEscortFrame(
                        entry.Key,
                        state.SlaveAgentVisuals);
                }
                catch
                {
                    // لا توقف تحديث الخريطة بسبب مشكلة في المرئي.
                }
            }
        }

        internal static void RemoveForCarrier(MobileParty carrier)
        {
            if (carrier == null)
            {
                return;
            }

            object[] partyVisuals;

            lock (Sync)
            {
                partyVisuals = Visuals
                    .Where(pair =>
                        ReferenceEquals(pair.Value.Carrier, carrier))
                    .Select(pair => pair.Key)
                    .ToArray();
            }

            foreach (object partyVisual in partyVisuals)
            {
                RemoveForVisual(partyVisual);
            }
        }

        internal static void RemoveForVisual(object partyVisual)
        {
            if (partyVisual == null)
            {
                return;
            }

            VisualState state;

            lock (Sync)
            {
                if (!Visuals.TryGetValue(partyVisual, out state))
                {
                    return;
                }

                Visuals.Remove(partyVisual);
            }

            ResetAgentVisuals(state.SlaveAgentVisuals);
        }

        private static void PrepareWalkingArguments(
            MethodInfo addCharacterMethod,
            object[] arguments)
        {
            ParameterInfo[] parameters =
                addCharacterMethod.GetParameters();

            for (int i = 0;
                 i < parameters.Length && i < arguments.Length;
                 i++)
            {
                string parameterName =
                    parameters[i].Name ?? string.Empty;

                Type parameterType =
                    parameters[i].ParameterType;

                if (parameterType.IsByRef)
                {
                    parameterType = parameterType.GetElementType();
                }

                if (parameterName.IndexOf(
                        "banner",
                        StringComparison.OrdinalIgnoreCase) >= 0 &&
                    parameterType == typeof(string))
                {
                    arguments[i] = null;
                }
                else if (parameterName.IndexOf(
                             "wield",
                             StringComparison.OrdinalIgnoreCase) >= 0 &&
                         parameterType == typeof(int))
                {
                    arguments[i] = -1;
                }
                else if (parameterName.IndexOf(
                             "mountAction",
                             StringComparison.OrdinalIgnoreCase) >= 0 &&
                         parameterType.IsValueType)
                {
                    arguments[i] =
                        Activator.CreateInstance(parameterType);
                }
            }
        }

        private static void SyncEscortFrame(
            object partyVisual,
            object escortAgentVisuals)
        {
            try
            {
                object carrierAgentVisuals =
                    GetHumanAgentVisuals(partyVisual);

                object carrierMapVisuals =
                    GetMapAgentVisuals(carrierAgentVisuals);

                object escortMapVisuals =
                    GetMapAgentVisuals(escortAgentVisuals);

                if (carrierMapVisuals == null ||
                    escortMapVisuals == null)
                {
                    return;
                }

                BindingFlags flags =
                    BindingFlags.Instance |
                    BindingFlags.Public |
                    BindingFlags.NonPublic;

                MethodInfo getFrame = carrierMapVisuals
                    .GetType()
                    .GetMethods(flags)
                    .FirstOrDefault(method =>
                        method.Name == "GetFrame" &&
                        method.GetParameters().Length == 0);

                MethodInfo setFrame = escortMapVisuals
                    .GetType()
                    .GetMethods(flags)
                    .FirstOrDefault(method =>
                    {
                        if (method.Name != "SetFrame")
                            return false;

                        ParameterInfo[] parameters =
                            method.GetParameters();

                        return parameters.Length == 1 &&
                               parameters[0].ParameterType.IsByRef;
                    });

                if (getFrame == null || setFrame == null)
                    return;

                object frame = getFrame.Invoke(
                    carrierMapVisuals,
                    null);

                if (frame == null)
                    return;

                OffsetEscortFrameSide(frame);

                setFrame.Invoke(
                    escortMapVisuals,
                    new object[] { frame });

                MethodInfo setVisible = escortMapVisuals
                    .GetType()
                    .GetMethods(flags)
                    .FirstOrDefault(method =>
                    {
                        if (method.Name != "SetVisible")
                            return false;

                        ParameterInfo[] parameters =
                            method.GetParameters();

                        return parameters.Length == 1 &&
                               parameters[0].ParameterType == typeof(bool);
                    });

                if (setVisible != null)
                {
                    setVisible.Invoke(
                        escortMapVisuals,
                        new object[] { true });
                }
            }
            catch
            {
                // أبقِ خطأ المرئي محصورًا في هذا التحديث.
            }
        }

        private static void OffsetEscortFrameSide(object frame)
        {
            Type frameType = frame.GetType();

            FieldInfo originField =
                AccessTools.Field(frameType, "origin");

            if (originField == null)
                return;

            object origin = originField.GetValue(frame);

            if (origin == null)
                return;

            Type originType = origin.GetType();

            FieldInfo xField =
                AccessTools.Field(originType, "x");

            FieldInfo yField =
                AccessTools.Field(originType, "y");

            FieldInfo zField =
                AccessTools.Field(originType, "z");

            if (xField == null)
                return;

            const float distance = 0.65f;

            // إذا لم يتوفر محور الجانب المحلي، استخدم إزاحة X كخيار احتياطي.
            float dx = distance;
            float dy = 0f;
            float dz = 0f;

            FieldInfo rotationField =
                AccessTools.Field(frameType, "rotation");

            if (rotationField != null)
            {
                object rotation = rotationField.GetValue(frame);

                if (rotation != null)
                {
                    FieldInfo sideField =
                        AccessTools.Field(rotation.GetType(), "s");

                    object side = sideField != null
                        ? sideField.GetValue(rotation)
                        : null;

                    if (side != null)
                    {
                        FieldInfo sideX =
                            AccessTools.Field(side.GetType(), "x");
                        FieldInfo sideY =
                            AccessTools.Field(side.GetType(), "y");
                        FieldInfo sideZ =
                            AccessTools.Field(side.GetType(), "z");

                        if (sideX != null &&
                            sideY != null &&
                            sideZ != null)
                        {
                            dx = Convert.ToSingle(sideX.GetValue(side)) *
                                 distance;
                            dy = Convert.ToSingle(sideY.GetValue(side)) *
                                 distance;
                            dz = Convert.ToSingle(sideZ.GetValue(side)) *
                                 distance;
                        }
                    }
                }
            }

            xField.SetValue(
                origin,
                Convert.ToSingle(xField.GetValue(origin)) + dx);

            if (yField != null)
            {
                yField.SetValue(
                    origin,
                    Convert.ToSingle(yField.GetValue(origin)) + dy);
            }

            if (zField != null)
            {
                zField.SetValue(
                    origin,
                    Convert.ToSingle(zField.GetValue(origin)) + dz);
            }

            originField.SetValue(frame, origin);
        }

        private static object GetMapAgentVisuals(
                object agentVisuals)
        {
            if (agentVisuals == null)
            {
                return null;
            }

            MethodInfo getVisuals =
                AccessTools.Method(
                    agentVisuals.GetType(),
                    "GetVisuals");

            return getVisuals != null
                ? getVisuals.Invoke(agentVisuals, null)
                : null;
        }

        private static void ResetAgentVisuals(
            object agentVisuals)
        {
            if (agentVisuals == null)
            {
                return;
            }

            try
            {
                MethodInfo reset =
                    AccessTools.Method(
                        agentVisuals.GetType(),
                        "Reset");

                if (reset != null)
                {
                    reset.Invoke(agentVisuals, null);
                }
            }
            catch
            {
            }
        }

        private static object GetHumanAgentVisuals(
            object partyVisual)
        {
            if (partyVisual == null)
            {
                return null;
            }

            Type type = partyVisual.GetType();
            PropertyInfo property =
                AccessTools.Property(type, "HumanAgentVisuals");

            if (property != null)
            {
                MethodInfo getter = property.GetGetMethod(true);

                if (getter != null)
                {
                    return getter.Invoke(partyVisual, null);
                }
            }

            FieldInfo field = FindHumanAgentVisualsField(type);

            return field != null
                ? field.GetValue(partyVisual)
                : null;
        }

        private static bool SetHumanAgentVisuals(
            object partyVisual,
            object value)
        {
            if (partyVisual == null)
            {
                return false;
            }

            Type type = partyVisual.GetType();
            FieldInfo field = FindHumanAgentVisualsField(type);

            if (field != null)
            {
                field.SetValue(partyVisual, value);
                return true;
            }

            PropertyInfo property =
                AccessTools.Property(type, "HumanAgentVisuals");

            if (property == null)
            {
                return false;
            }

            MethodInfo setter = property.GetSetMethod(true);

            if (setter == null)
            {
                return false;
            }

            setter.Invoke(partyVisual, new[] { value });
            return true;
        }

        private static FieldInfo FindHumanAgentVisualsField(
            Type type)
        {
            FieldInfo field =
                AccessTools.Field(type, "_humanAgentVisuals") ??
                AccessTools.Field(type, "humanAgentVisuals");

            if (field != null)
            {
                return field;
            }

            return type
                .GetFields(
                    BindingFlags.Instance |
                    BindingFlags.Public |
                    BindingFlags.NonPublic)
                .FirstOrDefault(candidate =>
                    candidate.Name.IndexOf(
                        "humanAgentVisuals",
                        StringComparison.OrdinalIgnoreCase) >= 0);
        }

        private static PartyBase GetPartyBase(object visual)
        {
            if (visual == null)
            {
                return null;
            }

            Type type = visual.GetType();

            FieldInfo field =
                AccessTools.Field(type, "PartyBase") ??
                AccessTools.Field(type, "_partyBase");

            if (field != null)
            {
                PartyBase partyFromField =
                    field.GetValue(visual) as PartyBase;

                if (partyFromField != null)
                {
                    return partyFromField;
                }
            }

            PropertyInfo property =
                AccessTools.Property(type, "PartyBase");

            if (property == null)
            {
                return null;
            }

            MethodInfo getter = property.GetGetMethod(true);

            return getter != null
                ? getter.Invoke(visual, null) as PartyBase
                : null;
        }

        private static bool IsCarrierName(TextObject partyName)
        {
            if (partyName == null)
            {
                return false;
            }

            string actualName = partyName.ToString();

            return MatchesCarrierName(
                       actualName,
                       "SSP_YARD_TRANSPORT_PARTY",
                       "Slave Carrier") ||
                   MatchesCarrierName(
                       actualName,
                       "SSP_NPC_CARRIER_NAME",
                       "Captive Carrier") ||
                   MatchesCarrierName(
                       actualName,
                       "SSP_NPC_SLAVE_TRADER_PARTY",
                       "Slave Trader's Caravan");
        }

        private static bool MatchesCarrierName(
            string actualName,
            string textId,
            string fallback)
        {
            if (string.Equals(
                    actualName,
                    fallback,
                    StringComparison.Ordinal))
            {
                return true;
            }

            TextObject localizedName =
                new TextObject("{=" + textId + "}" + fallback);

            return string.Equals(
                actualName,
                localizedName.ToString(),
                StringComparison.Ordinal);
        }

        private static CharacterObject FindEscortCaptive(
    MobileParty carrier)
        {
            if (carrier == null || carrier.PrisonRoster == null)
                return null;

            foreach (TroopRosterElement element
                     in carrier.PrisonRoster.GetTroopRoster())
            {
                if (element.Character != null &&
                    element.Number > 0 &&
                    !element.Character.IsHero)
                {
                    return element.Character;
                }
            }

            foreach (TroopRosterElement element
                     in carrier.PrisonRoster.GetTroopRoster())
            {
                if (element.Character != null && element.Number > 0)
                    return element.Character;
            }

            return null;
        }

        private static ItemObject FindFittingRaggedItem(
                EquipmentIndex slot,
                params string[] itemIds)
        {
            MBObjectManager objectManager =
                MBObjectManager.Instance;

            if (objectManager == null || itemIds == null)
            {
                return null;
            }

            foreach (string itemId in itemIds)
            {
                if (string.IsNullOrEmpty(itemId))
                {
                    continue;
                }

                ItemObject item =
                    objectManager.GetObject<ItemObject>(itemId);

                if (item != null &&
                    Equipment.IsItemFitsToSlot(slot, item))
                {
                    return item;
                }
            }

            return null;
        }
    }
}

[HarmonyPatch]
internal static class CarrierSlaveEscortMapVisualLifecyclePatch
{
    [HarmonyPrepare]
    private static bool Prepare()
    {
        try
        {
            bool hasTargets = TargetMethods().Any();
            if (!hasTargets)
            {
                SlaveSystemPlus.SlaveModLog.Write(
                    "CarrierSlaveEscortMapVisualLifecyclePatch skipped: no compatible PartyVisual lifecycle methods found.");
            }
            return hasTargets;
        }
        catch (Exception exception)
        {
            SlaveSystemPlus.SlaveModLog.Exception(
                "CarrierSlaveEscortMapVisualLifecyclePatch.Prepare",
                exception);
            return false;
        }
    }

    private static IEnumerable<MethodBase> TargetMethods()
    {
        Type partyVisualType =
            AccessTools.TypeByName("SandBox.View.Map.PartyVisual");

        if (partyVisualType == null)
        {
            yield break;
        }

        MethodInfo resetPartyIcon =
            AccessTools.Method(
                partyVisualType,
                "ResetPartyIcon");

        if (resetPartyIcon != null)
        {
            yield return resetPartyIcon;
        }

        MethodInfo releaseResources =
            AccessTools.Method(
                partyVisualType,
                "ReleaseResources");

        if (releaseResources != null)
        {
            yield return releaseResources;
        }
    }

    private static void Prefix(object __instance)
    {
        global::SlaveSystemPlus.CarrierSlaveEscortMapVisualPatch
            .RemoveForVisual(__instance);
    }
    internal static class CarrierTransferNotificationScope
    {
        [ThreadStatic]
        private static int _suppressionDepth;

        internal static bool IsSuppressed
        {
            get { return _suppressionDepth > 0; }
        }

        internal static IDisposable Begin()
        {
            _suppressionDepth++;
            return new SuppressionToken();
        }

        private sealed class SuppressionToken : IDisposable
        {
            private bool _disposed;

            public void Dispose()
            {
                if (_disposed)
                    return;

                _disposed = true;

                if (_suppressionDepth > 0)
                    _suppressionDepth--;
            }
        }
    }

    [HarmonyPatch]
    internal static class CarrierTransferNotificationPatch
    {
        private static IEnumerable<MethodBase> TargetMethods()
        {
            MethodInfo displayMessage = AccessTools.Method(
                typeof(InformationManager),
                "DisplayMessage",
                new[] { typeof(InformationMessage) });

            if (displayMessage != null)
                yield return displayMessage;

            Type managerType =
                AccessTools.TypeByName("TaleWorlds.Core.MBInformationManager") ??
                AccessTools.TypeByName("TaleWorlds.Library.MBInformationManager");

            if (managerType == null)
                yield break;

            BindingFlags flags =
                BindingFlags.Static |
                BindingFlags.Public |
                BindingFlags.NonPublic;

            foreach (MethodInfo method in managerType.GetMethods(flags))
            {
                if (method.Name == "AddQuickInformation")
                    yield return method;
            }
        }

        [HarmonyPrefix]
        private static bool Prefix()
        {
            return !CarrierTransferNotificationScope.IsSuppressed;
        }
    }
}