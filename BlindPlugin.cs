using System;
using System.Collections.Generic;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Unity.IL2CPP;
using EFT;
using EFT.Ballistics;
using EFT.InventoryLogic;
using HarmonyLib;
using Il2CppInterop.Runtime.Injection;
using UnityEngine;

namespace BLIND;

[BepInPlugin(PluginGuid, PluginName, PluginVersion)]
public sealed class BlindPlugin : BasePlugin
{
    public const string PluginGuid = "wozzy.blind";
    public const string PluginName = "BLIND";
    public const string PluginVersion = "1.0.0";
    public const float MaximumRangeSettingMeters = 75f;
    public const float MaximumEffectSettingDegrees = 100f;

    internal static ConfigEntry<bool> Enabled = null!;
    internal static ConfigEntry<float> MaximumRange = null!;
    internal static ConfigEntry<float> MaximumAimErrorDegrees = null!;
    internal static ConfigEntry<float> ExtraRecoilDegreesPerShot = null!;
    internal static ConfigEntry<bool> ShowDiagnostics = null!;
    public override void Load()
    {
        Enabled = Config.Bind("General", "Enabled", true, "Enable or disable flashlight effects on bots.");
        MaximumRange = Config.Bind(
            "Exposure",
            "MaximumRangeMeters",
            35f,
            new ConfigDescription(
                "Maximum distance at which a flashlight can affect a bot. Values are capped from 0 to 75 meters.",
                new AcceptableValueRange<float>(0f, MaximumRangeSettingMeters)));
        ClampRangeSetting();
        MaximumRange.SettingChanged += (_, _) => ClampRangeSetting();
        MaximumAimErrorDegrees = Config.Bind(
            "Effects",
            "MaximumAimErrorDegrees",
            4f,
            new ConfigDescription(
                "Maximum angular aim error at full exposure. Values are capped from 0 to 100 degrees.",
                new AcceptableValueRange<float>(0f, MaximumEffectSettingDegrees)));
        ExtraRecoilDegreesPerShot = Config.Bind(
            "Effects",
            "ExtraRecoilDegreesPerShot",
            0.5f,
            new ConfigDescription(
                "Additional vertical recoil applied per bot shot at full exposure. Values are capped from 0 to 100 degrees.",
                new AcceptableValueRange<float>(0f, MaximumEffectSettingDegrees)));
        ClampEffectSetting(MaximumAimErrorDegrees, nameof(MaximumAimErrorDegrees));
        ClampEffectSetting(ExtraRecoilDegreesPerShot, nameof(ExtraRecoilDegreesPerShot));
        MaximumAimErrorDegrees.SettingChanged += (_, _) => ClampEffectSetting(MaximumAimErrorDegrees, nameof(MaximumAimErrorDegrees));
        ExtraRecoilDegreesPerShot.SettingChanged += (_, _) => ClampEffectSetting(ExtraRecoilDegreesPerShot, nameof(ExtraRecoilDegreesPerShot));
        ShowDiagnostics = Config.Bind("Diagnostics", "ShowOverlay", false, "Show BLIND light, exposure, aim, and recoil diagnostics in-game.");
        Harmony.CreateAndPatchAll(typeof(BlindAimPatches), PluginGuid);
        Harmony.CreateAndPatchAll(typeof(BlindShotPatches), PluginGuid);
        Harmony.CreateAndPatchAll(typeof(BlindBallisticShotPatch), PluginGuid);
        ClassInjector.RegisterTypeInIl2Cpp<BlindRuntime>();
        AddComponent<BlindRuntime>();
        Log.LogInfo($"{PluginName} {PluginVersion} loaded.");
    }

    private void ClampRangeSetting()
    {
        float configuredValue = MaximumRange.Value;
        float cappedValue = float.IsNaN(configuredValue)
            ? 0f
            : Mathf.Clamp(configuredValue, 0f, MaximumRangeSettingMeters);
        if (configuredValue == cappedValue)
        {
            return;
        }

        MaximumRange.Value = cappedValue;
        Log.LogWarning($"MaximumRangeMeters value {configuredValue} is outside 0-{MaximumRangeSettingMeters}; capped to {cappedValue} meters.");
    }

    internal static float GetCappedEffectDegrees(ConfigEntry<float> setting)
    {
        return float.IsNaN(setting.Value)
            ? 0f
            : Mathf.Clamp(setting.Value, 0f, MaximumEffectSettingDegrees);
    }

    private void ClampEffectSetting(ConfigEntry<float> setting, string settingName)
    {
        float configuredValue = setting.Value;
        float cappedValue = float.IsNaN(configuredValue)
            ? 0f
            : Mathf.Clamp(configuredValue, 0f, MaximumEffectSettingDegrees);
        if (configuredValue == cappedValue)
        {
            return;
        }

        setting.Value = cappedValue;
        Log.LogWarning($"{settingName} value {configuredValue} is outside 0-{MaximumEffectSettingDegrees}; capped to {cappedValue} degrees.");
    }
}

public sealed class BlindRuntime : MonoBehaviour
{
    private const float LightRefreshInterval = 0.5f;
    private const float InitialControllerRetryInterval = 2f;
    private const float MaximumControllerRetryInterval = 30f;
    private const float AimPointHeight = 1.1f;
    private const float OverlayRefreshInterval = 0.25f;
    private const float RecoilRecoveryDegreesPerSecond = 12f;
    private const float MaximumAccumulatedRecoilDegrees = 100f;
    private static readonly Dictionary<int, ExposureSample> ExposureByBot = new(64);
    private static readonly Dictionary<int, RecoilSample> RecoilByBot = new(64);
    private static string _diagnosticText = "BLIND diagnostics\nWaiting for raid world...";
    private static GUIStyle? _diagnosticStyle;

    private readonly List<LightSample> _activeLights = new(4);
    private readonly HashSet<int> _seenControllerIds = new(8);
    private readonly RaycastHit[] _raycastHits = new RaycastHit[16];
    private Player? _cachedLocalPlayer;
    private TacticalComboVisualController[] _cachedLightControllers = Array.Empty<TacticalComboVisualController>();
    private float _nextUpdateTime;
    private float _nextControllerSearchTime;
    private float _controllerRetryInterval = InitialControllerRetryInterval;
    private float _nextDiagnosticRefreshTime;
    private int _nextPlayerIndex;
    private int _exposureGeneration = 1;

    internal static bool HasActiveSamples { get; private set; }
    internal static GameWorld? ActiveWorld { get; set; }
    internal static int ActiveLightCount { get; private set; }
    internal static int DetectedControllerCount { get; private set; }
    internal static int BotsCheckedThisCycle { get; private set; }
    internal static int ExposedBotsThisCycle { get; private set; }
    internal static float PeakExposureThisCycle { get; private set; }
    internal static long BotShotsIntercepted { get; private set; }
    internal static long ExposedBotShots { get; private set; }
    internal static long BallisticDirectionHooks { get; private set; }
    internal static long AimAdjustments { get; private set; }
    internal static long RecoilApplications { get; private set; }

    private static int ExposureGeneration { get; set; } = 1;
    private static int PreviousExposureGeneration { get; set; }

    public BlindRuntime(IntPtr pointer) : base(pointer)
    {
    }

    public void Update()
    {
        RefreshDiagnosticText();

        if (!BlindPlugin.Enabled.Value)
        {
            ActiveLightCount = 0;
            DetectedControllerCount = 0;
            if (HasActiveSamples || ExposureByBot.Count > 0 || _activeLights.Count > 0)
            {
                ClearExposureState();
                _activeLights.Clear();
            }

            return;
        }

        GameWorld? world = ActiveWorld;
        if (world == null || world.MainPlayer == null || world.AllAlivePlayersList == null)
        {
            if (_cachedLocalPlayer != null || HasActiveSamples || ExposureByBot.Count > 0)
            {
                ClearWorldState();
            }

            return;
        }

        Player localPlayer = world.MainPlayer;
        if (_cachedLocalPlayer != localPlayer)
        {
            _cachedLocalPlayer = localPlayer;
            _cachedLightControllers = Array.Empty<TacticalComboVisualController>();
            _nextControllerSearchTime = 0f;
            _controllerRetryInterval = InitialControllerRetryInterval;
            _nextPlayerIndex = 0;
            _nextUpdateTime = 0f;
            ResetDiagnosticCounters();
            ClearExposureState();
        }

        if (Time.time >= _nextUpdateTime)
        {
            _nextUpdateTime = Time.time + LightRefreshInterval;
            _activeLights.Clear();
            CollectActiveLights(localPlayer);

            if (_activeLights.Count == 0)
            {
                ClearExposureState();
                return;
            }

            HasActiveSamples = true;
        }

        var players = world.AllAlivePlayersList;
        int playerCount = players.Count;
        if (!HasActiveSamples || playerCount == 0)
        {
            return;
        }

        if (_nextPlayerIndex >= playerCount)
        {
            _nextPlayerIndex = 0;
            AdvanceExposureGeneration();
            BotsCheckedThisCycle = 0;
            ExposedBotsThisCycle = 0;
            PeakExposureThisCycle = 0f;
        }

        Player playerToCheck = players[_nextPlayerIndex++];
        if (playerToCheck == null || playerToCheck == localPlayer || playerToCheck.AIData == null)
        {
            return;
        }

        BotOwner botToCheck = playerToCheck.AIData.BotOwner;
        if (botToCheck == null || !botToCheck.isActiveAndEnabled)
        {
            return;
        }

        float exposure = GetExposure(botToCheck.transform, localPlayer.transform);
        ExposureByBot[botToCheck.GetInstanceID()] = new ExposureSample(_exposureGeneration, exposure);
        BotsCheckedThisCycle++;
        if (exposure > 0f)
        {
            ExposedBotsThisCycle++;
            PeakExposureThisCycle = Mathf.Max(PeakExposureThisCycle, exposure);
        }
    }

    public void OnGUI()
    {
        if (!BlindPlugin.ShowDiagnostics.Value)
        {
            return;
        }

        _diagnosticStyle ??= new GUIStyle(GUI.skin.box)
        {
            alignment = TextAnchor.UpperLeft,
            fontSize = 14,
            padding = new RectOffset(12, 12, 10, 10)
        };
        GUI.Box(new Rect(12f, 12f, 460f, 205f), _diagnosticText, _diagnosticStyle);
    }

    internal static void RecordBotShot()
    {
        BotShotsIntercepted++;
    }

    internal static void RecordExposedBotShot()
    {
        ExposedBotShots++;
    }

    internal static void RecordBallisticDirectionHook()
    {
        BallisticDirectionHooks++;
    }

    internal static void RecordAimAdjustment()
    {
        AimAdjustments++;
    }

    internal static void RecordRecoilApplication()
    {
        RecoilApplications++;
    }

    internal static float GetAccumulatedRecoilDegrees(BotOwner bot)
    {
        int botId = bot.GetInstanceID();
        if (!RecoilByBot.TryGetValue(botId, out RecoilSample sample))
        {
            return 0f;
        }

        float elapsed = Mathf.Max(0f, Time.time - sample.LastShotTime);
        float remainingDegrees = Mathf.Max(0f, sample.Degrees - elapsed * RecoilRecoveryDegreesPerSecond);
        if (remainingDegrees <= 0.001f)
        {
            RecoilByBot.Remove(botId);
            return 0f;
        }

        return remainingDegrees;
    }

    internal static void RecordRecoilAfterShot(BotOwner bot)
    {
        float exposure = GetExposure(bot);
        float addedDegrees = BlindPlugin.GetCappedEffectDegrees(BlindPlugin.ExtraRecoilDegreesPerShot) * exposure;
        if (addedDegrees <= 0f)
        {
            return;
        }

        float accumulatedDegrees = Mathf.Min(
            MaximumAccumulatedRecoilDegrees,
            GetAccumulatedRecoilDegrees(bot) + addedDegrees);
        RecoilByBot[bot.GetInstanceID()] = new RecoilSample(accumulatedDegrees, Time.time);
    }

    private void RefreshDiagnosticText()
    {
        if (!BlindPlugin.ShowDiagnostics.Value || Time.unscaledTime < _nextDiagnosticRefreshTime)
        {
            return;
        }

        _nextDiagnosticRefreshTime = Time.unscaledTime + OverlayRefreshInterval;
        GameWorld? world = ActiveWorld;
        bool worldReady = world != null && world.MainPlayer != null;
        int exposurePercent = Mathf.RoundToInt(PeakExposureThisCycle * 100f);
        _diagnosticText =
            $"BLIND diagnostics\n" +
            $"Mod: {(BlindPlugin.Enabled.Value ? "enabled" : "disabled")}    Raid world: {(worldReady ? "ready" : "not detected")}\n" +
            $"Light controllers: {DetectedControllerCount}    Active spot lights: {ActiveLightCount}\n" +
            $"Bots sampled this pass: {BotsCheckedThisCycle}    Exposed: {ExposedBotsThisCycle}    Peak: {exposurePercent}%\n" +
            $"Bot shots intercepted: {BotShotsIntercepted}    Exposed shots: {ExposedBotShots}\n" +
            $"Ballistic direction hooks: {BallisticDirectionHooks}\n" +
            $"Shot accuracy deviations: {AimAdjustments}\n" +
            $"Silent recoil contributions: {RecoilApplications}\n" +
            $"Settings: range {BlindPlugin.MaximumRange.Value:F0}m, aim {BlindPlugin.MaximumAimErrorDegrees.Value:F1}°, recoil {BlindPlugin.ExtraRecoilDegreesPerShot.Value:F2}°";
    }

    private static void ResetDiagnosticCounters()
    {
        ActiveLightCount = 0;
        DetectedControllerCount = 0;
        BotsCheckedThisCycle = 0;
        ExposedBotsThisCycle = 0;
        PeakExposureThisCycle = 0f;
        BotShotsIntercepted = 0;
        ExposedBotShots = 0;
        BallisticDirectionHooks = 0;
        AimAdjustments = 0;
        RecoilApplications = 0;
        RecoilByBot.Clear();
    }

    internal static float GetExposure(BotOwner? bot)
    {
        if (bot == null)
        {
            return 0f;
        }

        if (!ExposureByBot.TryGetValue(bot.GetInstanceID(), out ExposureSample sample))
        {
            return 0f;
        }

        return sample.Generation == ExposureGeneration || sample.Generation == PreviousExposureGeneration
            ? sample.Value
            : 0f;
    }

    private void AdvanceExposureGeneration()
    {
        if (ExposureGeneration == int.MaxValue)
        {
            ExposureByBot.Clear();
            ExposureGeneration = 1;
            PreviousExposureGeneration = 0;
        }
        else
        {
            PreviousExposureGeneration = ExposureGeneration;
            ExposureGeneration++;
        }

        _exposureGeneration = ExposureGeneration;
    }

    private void ClearExposureState()
    {
        HasActiveSamples = false;
        ActiveLightCount = 0;
        BotsCheckedThisCycle = 0;
        ExposedBotsThisCycle = 0;
        PeakExposureThisCycle = 0f;
        ExposureByBot.Clear();
        _nextPlayerIndex = 0;
        AdvanceExposureGeneration();
    }

    private void ClearWorldState()
    {
        ResetDiagnosticCounters();
        ClearExposureState();
        _activeLights.Clear();
        _cachedLocalPlayer = null;
        _cachedLightControllers = Array.Empty<TacticalComboVisualController>();
        _nextUpdateTime = 0f;
        _nextControllerSearchTime = 0f;
        _controllerRetryInterval = InitialControllerRetryInterval;
    }

    private void CollectActiveLights(Player localPlayer)
    {
        ActiveLightCount = 0;
        DetectedControllerCount = 0;
        _seenControllerIds.Clear();
        float configuredRange = Mathf.Clamp(
            BlindPlugin.MaximumRange.Value,
            0f,
            BlindPlugin.MaximumRangeSettingMeters);
        if (configuredRange <= 0f)
        {
            return;
        }

        if (localPlayer.HandsController is EFT.Player.FirearmController firearmController)
        {
            var weaponControllers = firearmController.Firearms?.TacticalComboVisualControllers;
            if (weaponControllers != null)
            {
                for (int i = 0; i < weaponControllers.Length; i++)
                {
                    AddControllerLights(weaponControllers[i], configuredRange);
                }
            }
        }

        var helmetControllers = localPlayer.HelmetLightControllers;
        if (helmetControllers != null)
        {
            foreach (TacticalComboVisualController controller in helmetControllers)
            {
                AddControllerLights(controller, configuredRange);
            }
        }

        if (_cachedLightControllers.Length == 0 && Time.time >= _nextControllerSearchTime)
        {
            _cachedLightControllers = localPlayer.GetComponentsInChildren<TacticalComboVisualController>(true);
            _nextControllerSearchTime = Time.time + _controllerRetryInterval;
            _controllerRetryInterval = Mathf.Min(_controllerRetryInterval * 2f, MaximumControllerRetryInterval);
        }

        foreach (TacticalComboVisualController controller in _cachedLightControllers)
        {
            AddControllerLights(controller, configuredRange);
        }

        DetectedControllerCount = _seenControllerIds.Count;
        ActiveLightCount = _activeLights.Count;
    }

    private void AddControllerLights(TacticalComboVisualController? controller, float configuredRange)
    {
        if (controller == null || !_seenControllerIds.Add(controller.GetInstanceID()))
        {
            return;
        }

        var lights = controller._lights;
        if (lights == null)
        {
            return;
        }

        for (int i = 0; i < lights.Length; i++)
        {
            Light light = lights[i];
            if (light == null || !light.isActiveAndEnabled || light.type != LightType.Spot)
            {
                continue;
            }

            float range = Mathf.Min(configuredRange, light.range);
            if (range <= 0f)
            {
                continue;
            }

            float halfAngle = Mathf.Clamp(light.spotAngle * 0.5f, 1f, 89f);
            float innerDot = Mathf.Cos(halfAngle * 0.8f * Mathf.Deg2Rad);
            float outerDot = Mathf.Cos(halfAngle * Mathf.Deg2Rad);
            _activeLights.Add(new LightSample(
                light.transform.position,
                light.transform.forward,
                range,
                innerDot,
                outerDot));
        }
    }

    private float GetExposure(Transform bot, Transform localPlayer)
    {
        Vector3 target = bot.position + Vector3.up * AimPointHeight;
        float strongestExposure = 0f;

        foreach (LightSample light in _activeLights)
        {
            Vector3 toTarget = target - light.Position;
            float distance = toTarget.magnitude;
            if (distance <= 0.01f || distance >= light.Range)
            {
                continue;
            }

            Vector3 direction = toTarget / distance;
            float alignment = Vector3.Dot(light.Forward, direction);
            if (alignment <= light.OuterDot)
            {
                continue;
            }

            float coneExposure = Mathf.Clamp01((alignment - light.OuterDot) / (light.InnerDot - light.OuterDot));
            coneExposure = coneExposure * coneExposure * (3f - 2f * coneExposure);
            if (coneExposure <= 0f || !HasLineOfSight(light.Position, direction, distance, localPlayer, bot))
            {
                continue;
            }

            float distanceFactor = 1f - distance / light.Range;
            float exposure = coneExposure * distanceFactor * distanceFactor;
            strongestExposure = Mathf.Max(strongestExposure, exposure);
        }

        return strongestExposure;
    }

    private bool HasLineOfSight(
        Vector3 source,
        Vector3 direction,
        float distance,
        Transform localPlayer,
        Transform bot)
    {
        const float OriginOffset = 0.1f;
        float rayDistance = distance - OriginOffset;
        if (rayDistance <= 0f)
        {
            return true;
        }

        var ray = new Ray(source + direction * OriginOffset, direction);
        int hitCount = Physics.RaycastNonAlloc(
            ray,
            _raycastHits,
            rayDistance,
            Physics.DefaultRaycastLayers,
            QueryTriggerInteraction.Ignore);

        if (hitCount >= _raycastHits.Length)
        {
            return false;
        }

        for (int i = 0; i < hitCount; i++)
        {
            Transform hit = _raycastHits[i].transform;
            if (hit == null || hit == localPlayer || hit.IsChildOf(localPlayer))
            {
                continue;
            }

            if (hit == bot || hit.IsChildOf(bot))
            {
                continue;
            }

            return false;
        }

        return true;
    }

    private readonly struct LightSample
    {
        public LightSample(Vector3 position, Vector3 forward, float range, float innerDot, float outerDot)
        {
            Position = position;
            Forward = forward;
            Range = range;
            InnerDot = innerDot;
            OuterDot = outerDot;
        }

        public Vector3 Position { get; }
        public Vector3 Forward { get; }
        public float Range { get; }
        public float InnerDot { get; }
        public float OuterDot { get; }
    }

    private readonly struct ExposureSample
    {
        public ExposureSample(int generation, float value)
        {
            Generation = generation;
            Value = value;
        }

        public int Generation { get; }
        public float Value { get; }
    }

    private readonly struct RecoilSample
    {
        public RecoilSample(float degrees, float lastShotTime)
        {
            Degrees = degrees;
            LastShotTime = lastShotTime;
        }

        public float Degrees { get; }
        public float LastShotTime { get; }
    }
}

internal static class BlindAimPatches
{
    [HarmonyPatch(typeof(GameWorld), nameof(GameWorld.OnGameStarted))]
    [HarmonyPostfix]
    private static void CacheWorld(GameWorld __instance)
    {
        BlindRuntime.ActiveWorld = __instance;
    }

    [HarmonyPatch(typeof(BotAimingData), nameof(BotAimingData.ShootDone))]
    [HarmonyPostfix]
    private static void AddSilentRecoil(BotAimingData __instance)
    {
        BotOwner? bot = __instance._owner;
        if (!BlindPlugin.Enabled.Value || bot == null)
        {
            return;
        }

        BlindRuntime.RecordRecoilAfterShot(bot);
    }

    internal static float SignedNoise(int id, int slice, int salt)
    {
        unchecked
        {
            int value = id;
            value = (value * 397) ^ slice;
            value = (value * 397) ^ salt;
            value ^= value >> 16;
            value *= 0x7feb352d;
            value ^= value >> 15;
            return (value & 0x00ffffff) / 8388607.5f - 1f;
        }
    }
}

[HarmonyPatch(typeof(EFT.Player.FirearmController.FireOperationBase), "MakeShot")]
internal static class BlindShotPatches
{
    internal struct ShotContext
    {
        public BotOwner? Bot;
        public float AimErrorDegrees;
        public float RecoilDegrees;
        public int Seed;
    }

    internal static ShotContext ActiveShotContext;
    private static int _shotSequence;

    [HarmonyPrefix]
    private static void BeginShot(
        EFT.Player.FirearmController.FireOperationBase __instance,
        out ShotContext __state)
    {
        __state = ActiveShotContext;
        ActiveShotContext = default;

        if (!BlindPlugin.Enabled.Value)
        {
            return;
        }

        Player? player = __instance.Player;
        if (player == null || player.AIData == null)
        {
            return;
        }

        BotOwner? bot = player.AIData.BotOwner;
        if (bot == null)
        {
            return;
        }

        BlindRuntime.RecordBotShot();
        float exposure = BlindRuntime.GetExposure(bot);
        if (exposure > 0f)
        {
            BlindRuntime.RecordExposedBotShot();
        }

        float aimErrorDegrees = BlindRuntime.HasActiveSamples
            ? BlindPlugin.GetCappedEffectDegrees(BlindPlugin.MaximumAimErrorDegrees) * exposure
            : 0f;
        float recoilDegrees = BlindRuntime.GetAccumulatedRecoilDegrees(bot);
        if (aimErrorDegrees <= 0.001f && recoilDegrees <= 0.001f)
        {
            return;
        }

        unchecked
        {
            _shotSequence++;
        }

        ActiveShotContext = new ShotContext
        {
            Bot = bot,
            AimErrorDegrees = aimErrorDegrees,
            RecoilDegrees = recoilDegrees,
            Seed = bot.GetInstanceID() ^ _shotSequence
        };
    }

    [HarmonyFinalizer]
    private static Exception? RestoreShotContext(ShotContext __state, Exception? __exception)
    {
        ActiveShotContext = __state;
        return __exception;
    }
}

[HarmonyPatch(typeof(BallisticsCalculator), nameof(BallisticsCalculator.CreateShot))]
internal static class BlindBallisticShotPatch
{
    [HarmonyPrefix]
    private static void ApplyShotDeviation(ref Vector3 direction)
    {
        BlindShotPatches.ShotContext context = BlindShotPatches.ActiveShotContext;
        if (context.Bot == null)
        {
            return;
        }

        BlindRuntime.RecordBallisticDirectionHook();

        float directionMagnitude = direction.magnitude;
        if (directionMagnitude <= 0.001f)
        {
            return;
        }

        Vector3 modifiedDirection = direction / directionMagnitude;
        Vector3 right = Vector3.Cross(Vector3.up, modifiedDirection).normalized;
        if (right.sqrMagnitude <= 0.001f)
        {
            right = Vector3.right;
        }

        float aimYaw = BlindAimPatches.SignedNoise(context.Seed, 0, 1) * context.AimErrorDegrees;
        float aimPitch = BlindAimPatches.SignedNoise(context.Seed, 0, 2) * context.AimErrorDegrees;
        float recoilYaw = BlindAimPatches.SignedNoise(context.Seed, 0, 3) * context.RecoilDegrees * 0.35f;
        modifiedDirection = Quaternion.AngleAxis(aimYaw + recoilYaw, Vector3.up) * modifiedDirection;
        modifiedDirection = Quaternion.AngleAxis(aimPitch + context.RecoilDegrees, right) * modifiedDirection;
        direction = modifiedDirection * directionMagnitude;
        if (context.AimErrorDegrees > 0.001f)
        {
            BlindRuntime.RecordAimAdjustment();
        }

        if (context.RecoilDegrees > 0.001f)
        {
            BlindRuntime.RecordRecoilApplication();
        }
    }
}
