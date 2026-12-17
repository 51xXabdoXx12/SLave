using System;
using System.Reflection;
using HarmonyLib;

namespace SlaveSystemPlus
{
    /// <summary>Logs entry/exit and managed exceptions during vanilla party-screen lifecycle.</summary>
    internal static class PartyScreenCrashLogger
    {
        private static readonly string[] LifecycleMethods =
        {
            "HandleInitialize",
            "HandleActivate",
            "HandleResume",
            "HandleTick",
            "OnFrameTick",
            "OnUpdate"
        };

        private static Type _partyScreenType;
        private static readonly object TickLogLock = new object();
        private static DateTime _nextTickLogUtc = DateTime.MinValue;

        internal static void Install(Harmony harmony)
        {
            try
            {
                Type screenType = AccessTools.TypeByName(
                    "SandBox.GauntletUI.GauntletPartyScreen") ??
                    AccessTools.TypeByName("SandBox.View.GauntletPartyScreen");

                if (screenType == null)
                {
                    SlaveModLog.Write("PartyScreenCrashLogger: party screen type not found");
                    return;
                }

                MethodInfo prefix = AccessTools.Method(
                    typeof(PartyScreenCrashLogger), "Prefix");
                MethodInfo postfix = AccessTools.Method(
                    typeof(PartyScreenCrashLogger), "Postfix");
                MethodInfo finalizer = AccessTools.Method(
                    typeof(PartyScreenCrashLogger), "Finalizer");

                _partyScreenType = screenType;
                int patchedCount = 0;
                BindingFlags flags = BindingFlags.Instance | BindingFlags.Public |
                                     BindingFlags.NonPublic | BindingFlags.DeclaredOnly;

                // Visit the party-screen type and its bases. Some Bannerlord versions
                // implement the lifecycle hooks on ScreenBase rather than on the
                // concrete GauntletPartyScreen class.
                for (Type current = screenType;
                     current != null && current != typeof(object);
                     current = current.BaseType)
                {
                    foreach (string name in LifecycleMethods)
                    {
                        foreach (MethodInfo target in current.GetMethods(flags))
                        {
                            if (target.Name != name ||
                                target.IsAbstract ||
                                target.GetMethodBody() == null)
                            {
                                continue;
                            }

                            try
                            {
                                harmony.Patch(
                                    target,
                                    new HarmonyMethod(prefix),
                                    new HarmonyMethod(postfix),
                                    null,
                                    new HarmonyMethod(finalizer));
                                patchedCount++;
                                SlaveModLog.Write("PartyScreenCrashLogger patched " + target);
                            }
                            catch (Exception exception)
                            {
                                SlaveModLog.Exception(
                                    "PartyScreenCrashLogger.Patch " + target,
                                    exception);
                            }
                        }
                    }
                }

                SlaveModLog.Write(
                    "PartyScreenCrashLogger installed; concrete hooks patched=" + patchedCount);
            }
            catch (Exception exception)
            {
                SlaveModLog.Exception("PartyScreenCrashLogger.Install", exception);
            }
        }

        private static void Prefix(object __instance, MethodBase __originalMethod)
        {
            if (!IsPartyScreen(__instance) || !ShouldLogLifecycle(__originalMethod))
                return;

            SlaveModLog.Enter("VANILLA " + __originalMethod.DeclaringType.FullName +
                              "." + __originalMethod.Name);
        }

        private static void Postfix(object __instance, MethodBase __originalMethod)
        {
            if (!IsPartyScreen(__instance) || !ShouldLogLifecycle(__originalMethod))
                return;

            SlaveModLog.Checkpoint(
                "VANILLA " + __originalMethod.DeclaringType.FullName +
                "." + __originalMethod.Name,
                "returned normally");
        }

        private static Exception Finalizer(
            object __instance,
            Exception __exception,
            MethodBase __originalMethod)
        {
            if (IsPartyScreen(__instance) && __exception != null)
            {
                SlaveModLog.Exception(
                    "VANILLA " + __originalMethod.DeclaringType.FullName +
                    "." + __originalMethod.Name,
                    __exception);
            }

            return __exception;
        }

        private static bool ShouldLogLifecycle(MethodBase method)
        {
            if (method == null ||
                (method.Name != "HandleTick" &&
                 method.Name != "OnFrameTick" &&
                 method.Name != "OnUpdate"))
            {
                return true;
            }

            lock (TickLogLock)
            {
                DateTime now = DateTime.UtcNow;
                if (now < _nextTickLogUtc)
                    return false;

                _nextTickLogUtc = now.AddSeconds(1);
                return true;
            }
        }

        private static bool IsPartyScreen(object instance)
        {
            Type screenType = _partyScreenType;
            return instance != null &&
                   screenType != null &&
                   screenType.IsInstanceOfType(instance);
        }
    }
}
