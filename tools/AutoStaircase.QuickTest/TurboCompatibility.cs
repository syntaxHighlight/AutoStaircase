using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Input;
using StardewModdingAPI;
using StardewValley;

namespace AutoStaircase.QuickTest;

internal static class TurboCompatibility
{
    private const string TurboId = "Primm.Turbo";

    private static readonly MethodInfo InstanceUpdate =
        AccessTools.DeclaredMethod(typeof(Game1), nameof(Game1.Instance_Update), [typeof(GameTime)]);

    private static Action<Game1, GameTime> runInstanceUpdate = null!;
    private static PhaseSpeed? phaseSpeed;
    private static int drawSkipCounter;
    internal static bool BenchmarkActive;
    internal static bool BackgroundBenchmarkActive;
    internal static bool BackgroundDrawThrottleActive;

    internal static void Apply(IModRegistry mods, IMonitor monitor, ITranslationHelper translation, string patchId,
        QuickTestConfig config)
    {
        var harmony = new Harmony(patchId);
        if (BackgroundBenchmarkActive)
            ApplyBackgroundPatches(harmony, monitor);

        if (mods.Get(TurboId)?.Manifest.Version.Equals(new SemanticVersion(1, 1, 0)) != true)
            return;

        var prefix = Harmony.GetPatchInfo(InstanceUpdate)?.Prefixes.FirstOrDefault(patch => patch.owner == TurboId);
        if (prefix is null)
        {
            monitor.Log(translation.Get("turbo.update-unavailable"), LogLevel.Warn);
            return;
        }

        var runnerUpdate = AccessTools.DeclaredMethod(typeof(GameRunner), "Update", [typeof(GameTime)])
            ?? throw new InvalidOperationException("QuickTest could not find GameRunner.Update(GameTime) for Turbo 1.1.0.");
        runInstanceUpdate = InstanceUpdate.CreateDelegate<Action<Game1, GameTime>>();
        harmony.Patch(runnerUpdate,
            prefix: new HarmonyMethod(typeof(TurboCompatibility), nameof(ForceUnpausedPrefix)),
            transpiler: new HarmonyMethod(typeof(TurboCompatibility), nameof(RedirectInstanceUpdate)));
        monitor.Log("Connected Turbo 1.1.0 to the QuickTest game loop.", LogLevel.Trace);

        if (config.StartExtreme)
        {
            var status = mods.GetApi<IAutomationStatus>("unlikely.AutoStaircase");
            var speed = prefix.PatchMethod.DeclaringType!.Assembly.GetType("Turbo.ModEntry")?.GetField("speed");
            if (status is null || speed is not { IsStatic: true } || speed.FieldType != typeof(double))
                monitor.Log(translation.Get("turbo.phase-speed-unavailable"), LogLevel.Warn);
            else
                phaseSpeed = new PhaseSpeed(config, status, AccessTools.StaticFieldRefAccess<double>(speed));
        }
    }

    private static void ApplyBackgroundPatches(Harmony harmony, IMonitor monitor)
    {
        MethodInfo? isActiveGetter = AccessTools.PropertyGetter(typeof(Game), nameof(Game.IsActive));
        if (isActiveGetter is not null)
            harmony.Patch(isActiveGetter, prefix: new HarmonyMethod(typeof(TurboCompatibility), nameof(ForceIsActivePrefix)));

        foreach (MethodInfo method in typeof(Mouse).GetMethods(BindingFlags.Public | BindingFlags.Static))
        {
            if (method.Name == nameof(Mouse.GetState) && method.ReturnType == typeof(MouseState))
                harmony.Patch(method, prefix: new HarmonyMethod(typeof(TurboCompatibility), nameof(EmptyMouseStatePrefix)));
        }

        foreach (MethodInfo method in typeof(Keyboard).GetMethods(BindingFlags.Public | BindingFlags.Static))
        {
            if (method.Name == nameof(Keyboard.GetState) && method.ReturnType == typeof(KeyboardState))
                harmony.Patch(method, prefix: new HarmonyMethod(typeof(TurboCompatibility), nameof(EmptyKeyboardStatePrefix)));
        }

        foreach (MethodInfo method in typeof(GamePad).GetMethods(BindingFlags.Public | BindingFlags.Static))
        {
            if (method.Name == nameof(GamePad.GetState) && method.ReturnType == typeof(GamePadState))
                harmony.Patch(method, prefix: new HarmonyMethod(typeof(TurboCompatibility), nameof(EmptyGamePadStatePrefix)));
        }

        MethodInfo? runnerDraw = AccessTools.DeclaredMethod(typeof(GameRunner), "Draw", [typeof(GameTime)]);
        if (runnerDraw is not null)
            harmony.Patch(runnerDraw, prefix: new HarmonyMethod(typeof(TurboCompatibility), nameof(ThrottleDrawPrefix)));

        monitor.Log("Enabled QuickTest background benchmark isolation (IsActive + physical input isolation + draw throttling).", LogLevel.Info);
    }

    private static bool ForceIsActivePrefix(ref bool __result)
    {
        if (!BackgroundBenchmarkActive)
            return true;
        __result = true;
        return false;
    }

    private static bool EmptyMouseStatePrefix(ref MouseState __result)
    {
        if (!BackgroundBenchmarkActive)
            return true;
        __result = default;
        return false;
    }

    private static bool EmptyKeyboardStatePrefix(ref KeyboardState __result)
    {
        if (!BackgroundBenchmarkActive)
            return true;
        __result = default;
        return false;
    }

    private static bool EmptyGamePadStatePrefix(ref GamePadState __result)
    {
        if (!BackgroundBenchmarkActive)
            return true;
        __result = default;
        return false;
    }

    private static bool ThrottleDrawPrefix()
    {
        if (!BackgroundBenchmarkActive || !BackgroundDrawThrottleActive)
            return true;
        return ++drawSkipCounter % 120 == 0;
    }

    private static IEnumerable<CodeInstruction> RedirectInstanceUpdate(IEnumerable<CodeInstruction> instructions)
    {
        List<CodeInstruction> code = instructions.ToList();
        CodeInstruction[] calls = code.Where(instruction => instruction.Calls(InstanceUpdate)).ToArray();
        if (calls.Length != 1)
            throw new InvalidOperationException("QuickTest expected one call to Game1.Instance_Update in GameRunner.Update.");

        // The JIT can inline Instance_Update and bypass Turbo's Harmony prefix. The delegate reaches the patched method.
        calls[0].opcode = OpCodes.Call;
        calls[0].operand = AccessTools.DeclaredMethod(typeof(TurboCompatibility), nameof(RunInstanceUpdate));
        return code;
    }

    private static void ForceUnpausedPrefix()
    {
        if (!BenchmarkActive)
            return;

        if (Game1.options is not null)
            Game1.options.pauseWhenOutOfFocus = false;
        if (GameRunner.instance is not null)
        {
            if (BackgroundBenchmarkActive)
                GameRunner.instance.InactiveSleepTime = TimeSpan.Zero;
            if (GameRunner.instance.gameInstances is { } instances)
            {
                for (int i = 0; i < instances.Count; i++)
                {
                    if (instances[i].instanceOptions is not null)
                        instances[i].instanceOptions.pauseWhenOutOfFocus = false;
                }
            }
        }
    }

    private static void RunInstanceUpdate(Game1 game, GameTime gameTime)
    {
        phaseSpeed?.Update();
        runInstanceUpdate(game, gameTime);
    }

    private sealed class PhaseSpeed(QuickTestConfig config, IAutomationStatus status, AccessTools.FieldRef<double> speed)
    {
        private double? manualSpeed;

        public void Update()
        {
            bool? mining = Context.IsWorldReady && !Context.IsMultiplayer ? status.GetMiningActivity() : null;
            if (mining is null || (config.DescentSpeed is null && config.MiningSpeed is null))
            {
                if (manualSpeed is double previous)
                    speed() = previous;
                manualSpeed = null;
                return;
            }

            manualSpeed ??= speed();
            speed() = (mining.Value ? config.MiningSpeed : config.DescentSpeed) ?? manualSpeed.Value;
        }
    }
}

public interface IAutomationStatus
{
    bool? GetMiningActivity();
    bool StartContinuous();
    void StopAutomation();
    double GetLastUpdateMilliseconds();
    double EstimateItemValue(Item item);
}
