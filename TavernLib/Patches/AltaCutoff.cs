using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using HarmonyLib;
using MelonLoader;
using UnityEngine;

namespace TavernLib.Patches;

// Alta's services are gone. Their domain now belongs to someone else, and every call the game still makes there
// sends the player's token to a stranger or hangs until it times out. This cuts the game off from them:
// requests to the hosts below fail at once, the calls that only ask Alta something get an empty answer,
// Vivox voice never logs in, and Unity's analytics (Alta's Unity project) are switched off.
// Patches run last and stand aside when another mod (TavernEssentials, Steady) has already answered.
public static class AltaCutoff
{
    private static readonly string[] Hosts =
    {
        "townshiptale.com",                          // Alta's web API and account pages (not townshiptale.dev)
        "execute-api.ap-southeast-2.amazonaws.com",  // Alta's AWS gateways: analytics, live updates, test API
        "township-tale.sfo2.digitaloceanspaces.com", // cosmetic bundles; the bucket is deleted
        "vivox.com",                                 // Alta's voice chat account
        "xsolla.com",                                // Alta's shop checkout
        "cloud.unity3d.com",                         // Unity analytics and performance reports
        "operate-sdk-telemetry.unity3d.com",         // Unity Services telemetry
        "services.api.unity.com",                    // Unity Services sign-in
        "clients3.google.com",                       // the internet check, answered here instead
    };

    // Calls that only ask Alta something: type, method, parameter count. Skipped with an empty answer.
    private static readonly (string type, string method, int args)[] Calls =
    {
        ("Alta.Api.Client.HighLevel.UserApiClient", "RefreshLoginAsync", 0),
        ("Alta.Api.Client.HighLevel.ServicesApiClient", "GetPublicIpAddressAsync", 0),
        ("Alta.Api.Client.LowLevel.LowLevelApiClient", "EnqueueAnalyticsEvent", 1),
        ("Alta.Api.Client.HighLevel.PlayerReportsClient", "ViewAllReports", 2),
        ("Alta.Api.Client.HighLevel.ServerApiClient", "HasPermissionsInServer", 3),
        ("ATT.Analytics.AltaAnalyticsDispatcher", "OnAnalyticsEvent", 1),
        ("Alta.Voice.VivoxManager", "LoginVivoxClient", 0),
    };

    private static MelonPreferences_Entry<bool> _on;

    // UserData/MelonPreferences.cfg, [TavernLib] BlockAlta. For debugging; read once at startup.
    public static bool On => _on?.Value ?? true;

    private static readonly Dictionary<MethodBase, object> Answers = new();
    private static readonly HashSet<string> Seen = new();

    public static bool IsBlocked(string url)
    {
        if (string.IsNullOrEmpty(url)) return false;
        if (!url.Contains("://")) url = "https://" + url;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return false;
        return Hosts.Any(h => uri.Host.Equals(h, StringComparison.OrdinalIgnoreCase) || uri.Host.EndsWith("." + h, StringComparison.OrdinalIgnoreCase));
    }

    public static void Apply(HarmonyLib.Harmony harmony)
    {
        var prefs = MelonPreferences.CreateCategory("TavernLib");
        _on = prefs.CreateEntry("BlockAlta", true,
            description: "Cut the game off from Alta's services. Turn off only for debugging; needs a restart.");
        prefs.SaveToFile(false); // so the setting is in the file to find, even if the game never quits cleanly
        if (!On)
        {
            TavernLogger.Warn("Alta cutoff is off (BlockAlta = false): the game will contact Alta's old hosts.");
            return;
        }
        foreach (var (type, method, args) in Calls)
        {
            var target = AccessTools.TypeByName(type)?.GetMethods(AccessTools.allDeclared)
                .FirstOrDefault(m => m.Name == method && m.GetParameters().Length == args);
            if (target == null)
            {
                TavernLogger.Warn($"Alta cutoff: {type}.{method} not found");
                continue;
            }
            Answers[target] = target.ReturnType == typeof(void) ? null : Nothing(target.ReturnType);
            Patch(harmony, target, target.ReturnType == typeof(void) ? nameof(SkipVoid) : nameof(Skip));
        }

        // Every HttpClient request ends in one of these on Mono.
        var send = new[] { typeof(HttpRequestMessage), typeof(CancellationToken) };
        Patch(harmony, AccessTools.Method(typeof(HttpClientHandler), "SendAsync", send), nameof(Refuse));
        Patch(harmony, AccessTools.Method(typeof(HttpMessageInvoker), nameof(HttpMessageInvoker.SendAsync), send), nameof(Refuse));
        Patch(harmony, AccessTools.Method("UnityEngine.Networking.UnityWebRequest:SendWebRequest"), nameof(Redirect));
        Patch(harmony, AccessTools.Method(typeof(Application), nameof(Application.OpenURL)), nameof(DontOpen));
        Patch(harmony, AccessTools.Method("ApiAccess:IsConnectedToInternetInternal"), nameof(Online));
    }

    private static void Patch(HarmonyLib.Harmony harmony, MethodBase target, string prefix)
    {
        if (target == null) return;
        try
        {
            harmony.Patch(target, new HarmonyMethod(typeof(AltaCutoff), prefix) { priority = Priority.Last });
        }
        catch (Exception e)
        {
            TavernLogger.Warn($"Alta cutoff: couldn't patch {target.DeclaringType?.Name}.{target.Name}: {e.Message}");
        }
    }

    // Native code sends these, so they can only be switched off. Needs the engine running.
    public static void SwitchOffUnityAnalytics()
    {
        if (!On) return;
        Set("UnityEngine.Analytics.Analytics, UnityEngine.UnityAnalyticsModule", "enabled", false);
        Set("UnityEngine.Analytics.Analytics, UnityEngine.UnityAnalyticsModule", "deviceStatsEnabled", false);
        Set("UnityEngine.Analytics.Analytics, UnityEngine.UnityAnalyticsModule", "limitUserTracking", true);
        Set("UnityEngine.Analytics.PerformanceReporting, UnityEngine.PerformanceReportingModule", "enabled", false);
        Set("UnityEngine.CrashReportHandler.CrashReportHandler, UnityEngine.CrashReportingModule", "enableCaptureExceptions", false);
    }

    private static void Set(string type, string property, object value)
    {
        try
        {
            Type.GetType(type)?.GetProperty(property, BindingFlags.Public | BindingFlags.Static)?.SetValue(null, value);
        }
        catch (Exception e)
        {
            TavernLogger.Warn($"Alta cutoff: couldn't set {type.Split(',')[0]}.{property}: {e.Message}");
        }
    }

    private static void Note(string what)
    {
        lock (Seen)
            if (Seen.Add(what)) TavernLogger.Msg($"Alta cutoff: blocked {what}");
    }

    // A finished task with nothing in it: no IP (0.0.0.0), false, an empty list.
    private static object Nothing(Type returns)
    {
        if (!returns.IsGenericType) return Task.CompletedTask;
        var value = returns.GetGenericArguments()[0];
        object result = value == typeof(IPAddress) ? IPAddress.Any
            : value.IsGenericType && value.GetGenericTypeDefinition() == typeof(IEnumerable<>) ? Array.CreateInstance(value.GetGenericArguments()[0], 0)
            : value.IsValueType ? Activator.CreateInstance(value) : null;
        return typeof(Task).GetMethod(nameof(Task.FromResult)).MakeGenericMethod(value).Invoke(null, new[] { result });
    }

    private static bool Skip(MethodBase __originalMethod, ref object __result, bool __runOriginal)
    {
        if (!__runOriginal) return false;
        __result = Answers[__originalMethod];
        return SkipVoid(__originalMethod, true);
    }

    private static bool SkipVoid(MethodBase __originalMethod, bool __runOriginal)
    {
        if (!__runOriginal) return false;
        Note(__originalMethod.DeclaringType?.Name + "." + __originalMethod.Name);
        return false;
    }

    // Fails the way a timeout does, so the game takes its own error path without the wait.
    private static bool Refuse(HttpRequestMessage request, ref Task<HttpResponseMessage> __result, bool __runOriginal)
    {
        if (!__runOriginal) return false;
        var uri = request?.RequestUri;
        if (uri == null || !uri.IsAbsoluteUri || !IsBlocked(uri.ToString())) return true;
        // Once per endpoint, without ids.
        Note($"{request.Method} {uri.Host}/{string.Join("/", uri.AbsolutePath.Split('/').Where(p => p.Length > 0 && !char.IsDigit(p[0])))}");
        var failed = new TaskCompletionSource<HttpResponseMessage>();
        failed.SetException(new TaskCanceledException("Alta's services are gone (TavernLib)"));
        __result = failed.Task;
        return false;
    }

    // Points the request at a closed local port, so it fails at once.
    private static void Redirect(object __instance)
    {
        var url = Traverse.Create(__instance).Property("url");
        var value = url.GetValue<string>();
        if (!IsBlocked(value)) return;
        Note("web request to " + new Uri(value.Contains("://") ? value : "https://" + value).Host);
        url.SetValue("http://127.0.0.1:9/");
    }

    private static bool DontOpen(string url)
    {
        if (!IsBlocked(url)) return true;
        Note("opening " + url);
        return false;
    }

    // The game asks Google whether it's online. It is: a failed join says so anyway.
    private static bool Online(ref bool __result)
    {
        __result = true;
        return false;
    }
}
