using HarmonyLib;
using System.IO;
using System.Linq;
using TaleWorlds.CampaignSystem;
using TaleWorlds.Core;
using TaleWorlds.Library;
using TaleWorlds.ModuleManager;
using TaleWorlds.MountAndBlade;
using TaleWorlds.ObjectSystem;

namespace SlaveSystemPlus
{
    public sealed class SubModule : MBSubModuleBase
    {
        private Harmony _harmony;

        protected override void OnSubModuleLoad()
        {
            SlaveModLog.Start();
            SlaveModLog.Enter("SubModule.OnSubModuleLoad (build 2026-12-18a)");
            try
            {
                base.OnSubModuleLoad();
                SlaveModLog.Checkpoint("SubModule.OnSubModuleLoad", "before XmlLoader.ApplyDifficulty");
                XmlLoader.ApplyDifficulty();
                SlaveModLog.Checkpoint("SubModule.OnSubModuleLoad", "before XmlLoader.ApplySlaveTroopXmls");
                XmlLoader.ApplySlaveTroopXmls();
                SlaveModLog.Checkpoint("SubModule.OnSubModuleLoad", "XmlLoader.ApplySlaveTroopXmls completed");
                SlaveModLog.Checkpoint("SubModule.OnSubModuleLoad", "before PartyCharacterPriceHarmonyPatch.Install");
                bool pricePatchInstalled = PartyCharacterPriceHarmonyPatch.Install();
                SlaveModLog.Checkpoint("SubModule.OnSubModuleLoad", "price patch installed=" + pricePatchInstalled);
                _harmony = new Harmony("SlaveSystemPlus");
                SlaveModLog.Checkpoint("SubModule.OnSubModuleLoad", "before Harmony.PatchAll");
                _harmony.PatchAll();
                SlaveModLog.Checkpoint("SubModule.OnSubModuleLoad", "Harmony.PatchAll completed");
                PartyScreenCrashLogger.Install(_harmony);
                SlaveModLog.Checkpoint("SubModule.OnSubModuleLoad", "before CheatPartyTroopFilterPatch.Install");
                bool cheatFilterInstalled = CheatPartyTroopFilterPatch.Install(_harmony);
                SlaveModLog.Checkpoint("SubModule.OnSubModuleLoad", "cheat filter installed=" + cheatFilterInstalled);
            }
            catch (System.Exception exception)
            {
                SlaveModLog.Exception("SubModule.OnSubModuleLoad", exception);
                throw;
            }
        }

        protected override void OnBeforeInitialModuleScreenSetAsRoot()
        {
            base.OnBeforeInitialModuleScreenSetAsRoot();

            SlaveModSettings settings = SlaveModSettings.Instance;
            SlaveModLog.OnSettingChanged(
                settings != null && settings.EnableDiagnosticLogs);
        }

        protected override void OnGameStart(Game game, IGameStarter gameStarter)
        {
            SlaveModLog.Enter("SubModule.OnGameStart");
            base.OnGameStart(game, gameStarter);

            if (game.GameType is Campaign &&
                gameStarter is CampaignGameStarter campaignStarter)
            {
                SlaveModLog.Checkpoint("SubModule.OnGameStart", "adding SlaveSystemCampaignBehavior");
                campaignStarter.AddBehavior(new SlaveSystemCampaignBehavior());
            }
        }


    }
}