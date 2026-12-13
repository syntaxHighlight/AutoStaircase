using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Microsoft.Xna.Framework;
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
    internal static bool BenchmarkActive;

    internal static void Apply(IModRegistry mods, IMonitor monitor, ITranslationHelper translation, string patchId,
        QuickTestConfig config)
    {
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
        new Harmony(patchId).Patch(runnerUpdate,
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
        if (GameRunner.instance?.gameInstances is { } instances)
        {
            for (int i = 0; i < instances.Count; i++)
            {
                if (instances[i].instanceOptions is not null)
                    instances[i].instanceOptions.pauseWhenOutOfFocus = false;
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
}
