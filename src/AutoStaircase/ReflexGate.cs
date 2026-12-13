using System;
using System.Collections.Generic;
using Microsoft.Xna.Framework;
using StardewModdingAPI;
using StardewValley;
using StardewValley.Monsters;
using StardewValley.Projectiles;
using StardewValley.Tools;

namespace AutoStaircase;

internal enum ReflexOutcome
{
    Clear,
    Busy,
    RouteBlocked,
    Halt,
    NightCutoff
}

internal enum RingMode
{
    Luck,
    Magnetism
}

internal readonly record struct ReflexResult(
    ReflexOutcome Outcome,
    string? ReasonKey = null,
    bool IsRouteBlocked = false)
{
    internal static readonly ReflexResult ClearResult = new(ReflexOutcome.Clear);
    internal static readonly ReflexResult BusyResult = new(ReflexOutcome.Busy);
    internal static readonly ReflexResult NightCutoffResult = new(ReflexOutcome.NightCutoff);

    internal static ReflexResult RouteBlocked(string? reasonKey) =>
        new(ReflexOutcome.RouteBlocked, reasonKey ?? "status.monster-blocked", IsRouteBlocked: true);

    internal static ReflexResult Halt(string? reasonKey, bool isRouteBlocked = false) =>
        new(ReflexOutcome.Halt, reasonKey ?? "status.intervention-needed", isRouteBlocked);
}

/// <summary>
/// Layer 3 hard-reflex gate that executes ahead of the MPC planner and local DWA motion controller.
/// Coordinates night protection, emergency healing/nausea cure, melee self-defense, projectile
/// observation/interception, buff maintenance, and ring loadout switching.
/// </summary>
internal sealed class ReflexGate
{
    private readonly AutomaticInventory inventory;
    private ToolControls controls;
    private Survival survival;
    private RingLoadouts ringLoadouts = new();
    private ProjectileDefense? projectileDefense;
    private ProjectileDefense? activeProjectiles;
    private int observedProjectileTick = int.MinValue;
    private GameLocation? observedProjectileLocation;

    internal ReflexGate(ToolControls controls, AutomaticInventory inventory)
    {
        this.inventory = inventory;
        this.controls = controls ?? throw new ArgumentNullException(nameof(controls));
        survival = new Survival(this.controls);
    }

    internal ProjectileDefense? ActiveProjectiles => activeProjectiles;

    internal bool IsHandlingObstruction => survival.IsHandlingObstruction;

    internal void ObserveProjectiles(GameLocation location, Farmer farmer)
    {
        observedProjectileTick = Game1.ticks;
        observedProjectileLocation = location;
        if (HasActiveEnemyProjectiles(location))
        {
            projectileDefense ??= new ProjectileDefense();
            projectileDefense.Observe(location, farmer);
            activeProjectiles = projectileDefense.HasThreats ? projectileDefense : null;
        }
        else
        {
            activeProjectiles = null;
        }
    }

    internal void ObserveMeleeSwing(Farmer farmer, bool cancel) => survival.ObserveMeleeSwing(farmer, cancel);

    internal void CancelPendingRecovery() => survival.Supplies.CancelPendingRecovery();

    internal void EvaluateDaily(Farmer farmer, ModConfig config, bool manualInput)
    {
        var policy = config.DailyPolicy;
        if (!config.Enabled || !policy.Enabled || !Context.CanPlayerMove || farmer.currentLocation is not { } location
            || farmer.health <= 0 || !farmer.CanMove || farmer.UsingTool || farmer.FarmerSprite.PauseForSingleAnimation
            || Survival.IsActionBlocked(farmer) || Stairs.IsInputLocked(farmer) || Game1.isWarping
            || Game1.locationRequest is not null || Game1.currentMinigame is not null || !Game1.shouldTimePass()
            || farmer.swimming.Value || farmer.bathingClothes.Value || farmer.IsSitting() || farmer.isRidingHorse()
            || Game1.newDay || farmer.passedOut || Game1.timeOfDay >= 2600)
            return;

        survival.ObserveRecovery(location, farmer);
        bool nauseated = farmer.hasBuff(Buff.nauseous);
        policy.TryAct(new DailyActions(this, location, farmer, config, nauseated), manualInput,
            SupplyManager.FoodAllowedByOrder(farmer),
            SupplyManager.NeedsHealing(farmer, config.HealBelowHealth), nauseated);
    }

    private readonly struct DailyActions(ReflexGate gate, GameLocation location, Farmer farmer,
        ModConfig config, bool nauseated) : IDailyActions
    {
        public bool TryHeal() => gate.survival.Supplies.TryDailyHeal(farmer, config.HealingItemIds);

        public bool TryIntercept()
        {
            gate.ObserveProjectiles(location, farmer);
            return gate.activeProjectiles is { } shots && shots.Hits(Point.Zero)
                && (gate.survival.TryInterceptProjectile(location, farmer, config.WeaponIds, shots)
                    || gate.TryParryProjectile(farmer, config.WeaponIds, shots));
        }

        public bool TryDefend() => gate.survival.TryDailyDefense(location, farmer, config);

        public bool TryRemedy() => SupplyManager.FindDebuffRemedy(farmer, config.DebuffRemedyItemIds) is { } remedy
            && gate.survival.Supplies.TryStartRemedy(farmer, remedy);

        public bool TryBuff(bool drink) => gate.survival.Supplies.TryBuff(farmer, config, drink, nauseated,
            clearNausea: false, out _);
    }

    internal ReflexResult Evaluate(
        GameLocation location,
        Farmer farmer,
        ModConfig config,
        ToolControls controls,
        RouteMap? routes,
        Point? nextWaypoint,
        bool allowBuffs,
        bool hasActiveBlasts,
        bool isSingleDescent,
        Monster? focusTarget = null,
        bool inBlastDanger = false)
    {
        if (!ReferenceEquals(this.controls, controls))
        {
            this.controls = controls;
            survival = new Survival(controls);
        }

        controls.ReleaseFinished(farmer);
        if (controls.ChangedSelectionThisTick)
            return ReflexResult.BusyResult;

        if (farmer.health <= 0)
        {
            ClearStaleProjectiles(location);
            return ReflexResult.Halt("status.no-health");
        }

        if (!isSingleDescent && NightProtection.IsDue(Game1.timeOfDay, config.NightProtectionTime))
        {
            ClearStaleProjectiles(location);
            return ReflexResult.NightCutoffResult;
        }

        if (!Context.IsPlayerFree || Game1.isWarping || Game1.fadeToBlack || farmer.UsingTool || farmer.isEating)
        {
            ClearStaleProjectiles(location);
            return ReflexResult.BusyResult;
        }

        if (isSingleDescent)
        {
            ClearStaleProjectiles(location);
            return ReflexResult.ClearResult;
        }

        if (observedProjectileTick != Game1.ticks || !ReferenceEquals(observedProjectileLocation, location))
            ObserveProjectiles(location, farmer);

        bool standingInProjectilePath = activeProjectiles is not null && activeProjectiles.Hits(Point.Zero);
        if (inBlastDanger || standingInProjectilePath)
        {
            if (!farmer.CanMove || farmer.FarmerSprite.PauseForSingleAnimation || Survival.IsActionBlocked(farmer))
                return ReflexResult.BusyResult;

            if (SupplyManager.NeedsHealing(farmer, config.HealBelowHealth))
            {
                bool canEat = SupplyManager.FoodAllowedByOrder(farmer);
                var (healingItem, temporarilyBlocked) = canEat
                    ? SupplyManager.FindHealingItem(farmer, config.HealingItemIds)
                    : (null, false);

                if (healingItem is not null || !temporarilyBlocked)
                {
                    var (healStatus, healReason) = survival.Tick(
                        location,
                        farmer,
                        nextRouteTile: null,
                        config,
                        maintainBuffs: false,
                        allowWeaponSpecials: false,
                        focus: null);
                    if (healStatus != SurvivalStatus.Ready)
                        return MapSurvivalStatus(healStatus, healReason);
                }
                else if (farmer.hasBuff(Buff.nauseous)
                    && config.ClearNauseaForHealing
                    && SupplyManager.FindDebuffRemedy(farmer, config.DebuffRemedyItemIds) is { } remedy
                    && survival.Supplies.TryStartRemedy(farmer, remedy))
                {
                    return ReflexResult.BusyResult;
                }
            }

            // Allow instant melee intercept or last-moment sword parry of an incoming projectile
            // when not already inside a blast zone; otherwise yield to LocalDwa for sidestepping.
            if (!inBlastDanger && !hasActiveBlasts && standingInProjectilePath && activeProjectiles is not null)
            {
                if (survival.TryInterceptProjectile(location, farmer, config.WeaponIds, activeProjectiles))
                    return ReflexResult.BusyResult;
                if (TryParryProjectile(farmer, config.WeaponIds, activeProjectiles))
                    return ReflexResult.BusyResult;
            }

            // Yield immediate movement control to LocalDwa for blast/projectile evasion instead of locking in TryDefend.
            return ReflexResult.ClearResult;
        }

        Point? nextStep = ResolveImmediateStep(farmer.TilePoint, routes, nextWaypoint);
        bool effectiveAllowBuffs = allowBuffs && !hasActiveBlasts;

        var (status, reasonKey) = survival.Tick(
            location,
            farmer,
            nextRouteTile: nextStep,
            config,
            maintainBuffs: effectiveAllowBuffs,
            allowWeaponSpecials: !hasActiveBlasts,
            focus: focusTarget);

        return MapSurvivalStatus(status, reasonKey);
    }

    internal int HealthAfterAvailableRiskHealing(Farmer farmer, ModConfig config) =>
        survival.HealthAfterAvailableRiskHealing(farmer, config);

    internal bool TryPrepareForRisk(Farmer farmer, ModConfig config, int minimumRequiredHealth) =>
        survival.TryHealBeforeRisk(farmer, config, damage: 0, reserve: minimumRequiredHealth);

    internal bool TryPrepareForRisk(Farmer farmer, ModConfig config, int damage, int minimumRemainingHealth) =>
        survival.TryHealBeforeRisk(farmer, config, damage, minimumRemainingHealth);

    internal void UpdateRings(Farmer farmer, ModConfig config, RingMode mode)
    {
        if (config.AutoSwitchMiningRings)
            ringLoadouts.SetScene(farmer, mode == RingMode.Magnetism, inventory);
    }

    internal int PickupClicks(Farmer farmer, ModConfig config) =>
        config.AutoSwitchMiningRings ? ringLoadouts.PickupClicks(farmer) : 0;

    internal int PickupRadius(Farmer farmer, ModConfig config) =>
        config.AutoSwitchMiningRings
            ? ringLoadouts.PickupRadius(farmer)
            : farmer.GetAppliedMagneticRadius();

    internal void Reset()
    {
        controls.Reset();
        survival.Reset();
        ringLoadouts = new RingLoadouts();

        projectileDefense = null;
        activeProjectiles = null;
        observedProjectileTick = int.MinValue;
        observedProjectileLocation = null;
    }

    private static ReflexResult MapSurvivalStatus(SurvivalStatus status, string? reasonKey) =>
        status switch
        {
            SurvivalStatus.Ready => ReflexResult.ClearResult,
            SurvivalStatus.Busy => ReflexResult.BusyResult,
            SurvivalStatus.RouteBlocked => ReflexResult.RouteBlocked(reasonKey),
            SurvivalStatus.Halt => ReflexResult.Halt(reasonKey),
            _ => ReflexResult.ClearResult
        };

    private bool TryParryProjectile(Farmer player, IReadOnlyList<string> weaponIds, ProjectileDefense projectiles)
    {
        if (player.onBridge.Value || MeleeWeapon.defenseCooldown > 0
            || !projectiles.HasImminentParryableHit(maxTick: 5, out Vector2 incomingDir))
            return false;

        int facing = FacingToward(-incomingDir, player.FacingDirection);
        if (weaponIds.Count == 0)
            return FindDefenseSword(player) is { } sword
                && (controls.TryStartAttack(player, sword.Slot, sword.Weapon, facing, special: true)
                    || controls.ChangedSelectionThisTick);

        var items = player.Items;
        for (int priority = 0; priority < weaponIds.Count; priority++)
        {
            string id = weaponIds[priority];
            for (int slot = 0; slot < items.Count; slot++)
            {
                if (items[slot] is MeleeWeapon weapon && IsDefenseSword(weapon)
                    && ModConfig.ItemMatches(id, weapon.QualifiedItemId)
                    && (controls.TryStartAttack(player, slot, weapon, facing, special: true)
                        || controls.ChangedSelectionThisTick))
                    return true;
            }
        }

        return false;
    }

    private static bool IsDefenseSword(MeleeWeapon weapon) =>
        weapon.type.Value == MeleeWeapon.defenseSword
        && weapon.maxDamage.Value > 0
        && !weapon.isScythe()
        && !weapon.Name.Contains("Scythe");

    private static (int Slot, MeleeWeapon Weapon)? FindDefenseSword(Farmer player)
    {
        (int Slot, MeleeWeapon Weapon)? held = null;
        (int Slot, MeleeWeapon Weapon)? strongest = null;
        int currentSlot = player.CurrentToolIndex;
        var items = player.Items;
        for (int slot = 0; slot < items.Count; slot++)
        {
            if (items[slot] is not MeleeWeapon weapon || !IsDefenseSword(weapon))
                continue;

            var candidate = (slot, weapon);
            if (slot == currentSlot)
                held = candidate;
            if (strongest is not { } best || MeleeGeometry.DamageScore(weapon) > MeleeGeometry.DamageScore(best.Weapon))
                strongest = candidate;
        }

        return held ?? strongest;
    }

    private static int FacingToward(Vector2 direction, int fallback)
    {
        if (direction.LengthSquared() < 1e-4f)
            return fallback;
        return MathF.Abs(direction.X) >= MathF.Abs(direction.Y)
            ? (direction.X >= 0f ? 1 : 3)
            : (direction.Y >= 0f ? 2 : 0);
    }

    private void ClearStaleProjectiles(GameLocation location)
    {
        if (observedProjectileTick != Game1.ticks || !ReferenceEquals(observedProjectileLocation, location))
            activeProjectiles = null;
    }

    private static Point? ResolveImmediateStep(Point origin, RouteMap? routes, Point? nextWaypoint)
    {
        if (nextWaypoint is not Point target || target == origin)
            return null;

        if (MeleeGeometry.ManhattanDistance(target, origin) == 1)
            return target;

        if (routes is not null && routes.Origin == origin && routes.NextStep(target) is Point routeStep)
            return routeStep;

        int dx = target.X - origin.X;
        int dy = target.Y - origin.Y;
        return Math.Abs(dx) >= Math.Abs(dy)
            ? new Point(origin.X + Math.Sign(dx), origin.Y)
            : new Point(origin.X, origin.Y + Math.Sign(dy));
    }

    private static bool HasActiveEnemyProjectiles(GameLocation location)
    {
        if (location.projectiles.Count > 0)
        {
            foreach (Projectile shot in location.projectiles)
            {
                if (!shot.destroyMe && !shot.damagesMonsters.Value && !shot.ignoreCharacterCollisions.Value)
                    return true;
            }
        }

        var characters = location.characters;
        for (int i = 0; i < characters.Count; i++)
        {
            if (characters[i] is not DinoMonster dino)
                continue;

            foreach (DinoMonster.BreathProjectile breath in dino.projectiles)
            {
                if (breath.active.Value)
                    return true;
            }
        }

        return false;
    }
}
