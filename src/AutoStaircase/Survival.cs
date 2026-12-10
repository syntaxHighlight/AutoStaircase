using System;
using System.Collections.Generic;
using Microsoft.Xna.Framework;
using StardewValley;
using StardewValley.Enchantments;
using StardewValley.Monsters;
using StardewValley.Tools;
using SObject = StardewValley.Object;

namespace AutoStaircase;

internal enum SurvivalStatus
{
    Ready,
    Busy,
    Evading,
    RouteBlocked,
    Halt
}

internal sealed class Survival(ToolControls controls)
{
    internal const string NauseaRemedyTag = SupplyManager.NauseaRemedyTag;
    private const int MaximumIneffectiveSwings = 6;
    private const int ObstructionGraceTicks = 120;
    private const int ObstructionProgressPixels = 32;
    private const int RetryMovementPixels = 64;

    private enum ThreatKind { Contact, RouteObstruction, Approach }

    private readonly record struct Weapon(int Slot, MeleeWeapon Item);
    private readonly record struct ConfiguredWeapon(
        int Priority,
        int Slot,
        Tool Tool,
        bool HasBugKiller,
        bool HasCrusader,
        bool IsHeldSlingshot);
    private readonly record struct ThreatCandidate(
        Monster Monster,
        Rectangle Box,
        ThreatKind Kind,
        int Priority,
        bool NeedsBugKiller,
        bool ClosedShell,
        bool CanReach);
    private readonly record struct Threat(Monster Target, ThreatKind Kind, int? Facing, int? HitFrame, bool Guard, Point Center)
    {
        public bool WithinHitbox => HitFrame.HasValue;
    }
    private readonly record struct SwingPosition(Point Farmer, Point Target, bool WithinHitbox);
    private readonly record struct MeleeSwing(MeleeWeapon Weapon, bool CanRepeat);

    private struct WeaponBest
    {
        private Weapon? held;
        private Weapon? strongest;
        private Weapon? scythe;

        public void Add(int slot, MeleeWeapon weapon, int currentSlot)
        {
            var candidate = new Weapon(slot, weapon);
            if (weapon.isScythe())
            {
                if (scythe is not { } bestScythe || MeleeGeometry.DamageScore(weapon) > MeleeGeometry.DamageScore(bestScythe.Item))
                    scythe = candidate;
                return;
            }

            if (slot == currentSlot)
                held = candidate;
            if (strongest is not { } best || MeleeGeometry.DamageScore(weapon) > MeleeGeometry.DamageScore(best.Item))
                strongest = candidate;
        }

        public readonly Weapon? Best => held ?? strongest ?? scythe;
    }

    private readonly record struct WeaponInventory(
        Weapon? Standard,
        Weapon? BugKiller,
        Weapon? Crusader,
        int MaxAddedArea,
        bool HasAnyMelee);

    private struct FightProgress(Monster target)
    {
        public int Health = target.Health;
        public int Shell = MeleeGeometry.ShellHealth(target);
        public SwingPosition LastSwing;
        public int Misses;
        public bool RetriedAfterHealing;
        public bool RetriedAfterHitboxChange;

        public readonly bool HasHistory => Misses > 0 || RetriedAfterHealing || RetriedAfterHitboxChange;
        public readonly bool TookDamage(Monster monster) => monster.Health < Health || MeleeGeometry.ShellHealth(monster) < Shell;
        public readonly bool MovedAway(Point position) => MeleeGeometry.ManhattanDistance(position, LastSwing.Farmer) >= RetryMovementPixels;
        public readonly bool CanRetryChangedHitbox(Threat threat) => !RetriedAfterHitboxChange && threat.WithinHitbox
            && (!LastSwing.WithinHitbox || MeleeGeometry.ManhattanDistance(threat.Center, LastSwing.Target) >= RetryMovementPixels);
    }

    private static readonly Comparison<ConfiguredWeapon> CompareConfiguredWeapon = static (left, right) =>
    {
        int byPriority = left.Priority.CompareTo(right.Priority);
        if (byPriority != 0)
            return byPriority;
        int leftKey = left.IsHeldSlingshot ? -1 : left.Slot;
        int rightKey = right.IsHeldSlingshot ? -1 : right.Slot;
        return leftKey.CompareTo(rightKey);
    };

    private ToolSwing? shellSwing;
    private readonly SupplyManager supplies = new(controls);
    private readonly SlingshotCombat slingshot = new(controls);
    private readonly List<ThreatCandidate> meleeCandidates = [];
    private readonly List<ConfiguredWeapon> configuredWeapons = [];
    private GameLocation? combatLocation;
    private Monster? combatTarget;
    private FightProgress fight;
    private readonly Dictionary<Monster, FightProgress> inactiveFights = [];
    private bool swingPending;
    private MeleeSwing? meleeSwing;
    private Point? projectileSidestep;
    private int obstructedTicks;
    private Point obstructionStart;

    public bool IsHandlingObstruction => obstructedTicks > 0;

    internal int HealthAfterAvailableRiskHealing(Farmer player, ModConfig config) =>
        supplies.HealthAfterAvailableRiskHealing(player, config);

    internal bool TryHealBeforeRisk(Farmer player, ModConfig config, int damage, int reserve) =>
        supplies.TryHealBeforeRisk(player, config, damage, reserve);

    public (SurvivalStatus Status, string? ReasonKey) Tick(
        GameLocation location,
        Farmer player,
        Point? nextRouteTile,
        Point? projectileRouteTile,
        ModConfig config,
        bool maintainBuffs,
        bool allowWeaponSpecials,
        ProjectileDefense? projectiles,
        Func<Point, bool> tryProjectileStep,
        Monster? focus)
    {
        ReleaseFinishedShellSwing();
        controls.ReleaseFinished(player);
        if (player.health <= 0)
            return (SurvivalStatus.Halt, "status.no-health");

        if (!player.CanMove || player.UsingTool || player.FarmerSprite.PauseForSingleAnimation || IsActionBlocked(player))
            return (SurvivalStatus.Busy, null);

        bool recoveredHealth = supplies.ObservePendingRecovery(player);

        if (location != combatLocation)
        {
            ClearCombatProgress();
            combatLocation = location;
            supplies.ResetFloor();
        }

        ObserveCombatProgress(player.StandingPixel, recoveredHealth);

        bool canEat = !player.team.SpecialOrderRuleActive("SC_NO_FOOD");
        bool needsHealing = SupplyManager.NeedsHealing(player, config.HealBelowHealth);
        bool nauseated = player.hasBuff(Buff.nauseous);
        if (needsHealing)
        {
            var healingResult = supplies.TryHeal(player, config.HealingItemIds, canEat);
            if (healingResult.Status != SurvivalStatus.Ready)
                return healingResult;
        }
        else
        {
            supplies.ResetHealingFailures();
        }

        if (projectiles is not null)
        {
            if (projectileSidestep is Point sidestep && !Navigation.IsCentered(player.StandingPixel, sidestep)
                && !projectiles.Hits(Navigation.TileCenter(sidestep) - player.StandingPixel)
                && tryProjectileStep(sidestep))
                return (SurvivalStatus.Evading, null);

            projectileSidestep = null;
            Point intended = projectileRouteTile is Point next ? Navigation.TileCenter(next) - player.StandingPixel : Point.Zero;
            bool standingHit = projectiles.Hits(Point.Zero);
            if (standingHit && projectiles.IncomingDirection(intended) is Vector2 incoming)
            {
                if (TryInterceptProjectile(location, player, config.WeaponIds, projectiles))
                    return (SurvivalStatus.Busy, null);

                Span<int> order = stackalloc int[4] { 0, 1, 2, 3 };
                Span<float> scores = stackalloc float[4];
                for (int i = 0; i < 4; i++)
                {
                    Point dir = Navigation.Directions[i];
                    scores[i] = Math.Abs(dir.X * incoming.X + dir.Y * incoming.Y);
                }
                for (int i = 1; i < 4; i++)
                {
                    int index = order[i];
                    float score = scores[index];
                    int j = i - 1;
                    while (j >= 0 && scores[order[j]] > score)
                    {
                        order[j + 1] = order[j];
                        j--;
                    }
                    order[j + 1] = index;
                }

                for (int i = 0; i < 4; i++)
                {
                    Point step = Navigation.Directions[order[i]];
                    Point neighbor = player.TilePoint + step;
                    Point delta = Navigation.TileCenter(neighbor) - player.StandingPixel;
                    if (!projectiles.Hits(new Point(delta.X * Math.Abs(step.X), delta.Y * Math.Abs(step.Y)))
                        && tryProjectileStep(neighbor))
                    {
                        projectileSidestep = neighbor;
                        return (SurvivalStatus.Evading, null);
                    }
                }
            }
            else if (standingHit)
            {
                // The pending movement already clears the shot. Keep walking instead of starting an optional action.
                return (SurvivalStatus.Ready, null);
            }
        }
        else
        {
            projectileSidestep = null;
        }

        if (focus is { } target && FloorCombat.NeedsSeparation(player, target) && projectileRouteTile is Point retreat
            && retreat != player.TilePoint && (projectiles is null || !projectiles.Hits(Navigation.TileCenter(retreat) - player.StandingPixel))
            && tryProjectileStep(retreat))
            return (SurvivalStatus.Evading, null);

        // Decoupled from maintainBuffs so low-HP nauseated players can still cure and heal during active blasts,
        // and prioritized ahead of non-urgent Approach swings and ranged slingshot shots.
        SObject? healingRemedy = needsHealing && nauseated && canEat && config.ClearNauseaForHealing
            ? SupplyManager.FindDebuffRemedy(player, config.DebuffRemedyItemIds)
            : null;

        var combat = TryDefend(location, player, nextRouteTile, config,
            allowWeaponSpecials && !player.onBridge.Value, focus, healingRemedy);
        if (combat.Status != SurvivalStatus.Ready)
            return combat;

        if (maintainBuffs && canEat && supplies.TryMaintainSupplies(player, config, needsHealing, nauseated))
            return (SurvivalStatus.Busy, null);

        return (SurvivalStatus.Ready, null);
    }

    internal void TryCancelPickaxeRecovery() => shellSwing?.TryCancelRecovery();

    internal bool HasProjectileSidestep => projectileSidestep.HasValue;

    internal void CancelProjectileSidestep() => projectileSidestep = null;

    private bool TryInterceptProjectile(GameLocation location, Farmer player, IReadOnlyList<string> weaponIds, ProjectileDefense projectiles)
    {
        if (!Game1.IsMasterGame || player.onBridge.Value)
            return false;

        if (weaponIds.Count == 0)
            return FindNonScytheWeapon(player) is { } available && TryInterceptWith(available);

        var items = player.Items;
        for (int priority = 0; priority < weaponIds.Count; priority++)
        {
            string id = weaponIds[priority];
            for (int slot = 0; slot < items.Count; slot++)
            {
                if (items[slot] is MeleeWeapon weapon && weapon.maxDamage.Value > 0 && !weapon.isScythe()
                    && ModConfig.ItemMatches(id, weapon.QualifiedItemId) && TryInterceptWith(new Weapon(slot, weapon)))
                    return true;
            }
        }

        return false;

        bool TryInterceptWith(Weapon weapon)
        {
            Rectangle playerBox = player.GetBoundingBox();
            for (int turn = 0; turn < Navigation.Directions.Length; turn++)
            {
                int facing = (player.FacingDirection + turn) % Navigation.Directions.Length;
                Rectangle swipe = MeleeGeometry.GetFirstSwipeBox(weapon.Item, playerBox, facing);
                if (!projectiles.CanIntercept(location, swipe))
                    continue;

                if (controls.TryStartAttack(player, weapon.Slot, weapon.Item, facing, special: false))
                {
                    meleeSwing = new MeleeSwing(weapon.Item, CanRepeat: false);
                    return true;
                }
            }

            return false;
        }
    }

    public void TryRecoverOrRepeatMelee(GameLocation location, Farmer player, int healthThreshold, bool cancelRecovery, bool canRepeat = true)
    {
        if ((!cancelRecovery && !canRepeat) || meleeSwing is not { Weapon: var weapon } swing
            || combatTarget is not { } target || combatLocation != location || player.currentLocation != location
            || !player.UsingTool || player.CurrentTool != weapon || weapon.isOnSpecial || weapon.isScythe()
            || player.health <= 0 || IsActionBlocked(player) || Game1.farmEvent is not null
            || Game1.isWarping || Game1.locationRequest is not null || Game1.currentMinigame is not null
            || !Game1.shouldTimePass() || player.swimming.Value || player.bathingClothes.Value
            || player.onBridge.Value || player.IsSitting() || player.isRidingHorse())
            return;

        FarmerSprite sprite = player.FarmerSprite;
        int frame = sprite.currentAnimationIndex;
        if (!sprite.PauseForSingleAnimation || sprite.loopThisAnimation
            || MeleeGeometry.GetMeleeEndFrame(sprite, weapon.type.Value) is not int endFrame
            || frame < 0 || frame > endFrame || sprite.CurrentAnimation is not { } frames
            || frames.Count != endFrame + 1 || frames[endFrame].frameEndBehavior != Farmer.canMoveNow)
            return;

        // The native swipe callback runs on frame entry. Once the target took damage, release the
        // remaining swing and let the next update handle healing, movement or a fresh attack.
        if (cancelRecovery && frame < endFrame && !player.CanMove
            && frames[frame].frameStartBehavior == player.showSwordSwipe && fight.TookDamage(target))
        {
            meleeSwing = null;
            player.completelyStopAnimatingOrDoingAction();
            Farmer.canMoveNow(player);
            return;
        }

        if (!canRepeat || !swing.CanRepeat || frame != endFrame || SupplyManager.NeedsHealing(player, healthThreshold)
            || target is not { Health: > 0, IsMonster: true, IsInvisible: false }
            || target.isInvincible() || MeleeGeometry.HasClosedShell(target) || target is Mummy { reviveTimer.Value: > 0 }
            || !MeleeGeometry.CanDamageNow(target)
            || !location.characters.Contains(target) || !MeleeGeometry.CanReachMonster(location, player.TilePoint, target))
            return;

        // The native repeat keeps the same facing. Let the next normal decision re-aim if needed.
        if (MeleeGeometry.FindSwing(weapon, player.GetBoundingBox(), target, player.FacingDirection) is not { } aim
            || aim.Facing != player.FacingDirection)
            return;

        Point position = player.StandingPixel;
        Point center = target.GetBoundingBox().Center;
        ObserveCombatProgress(position, recoveredHealth: false);
        if (fight.Misses >= MaximumIneffectiveSwings)
            return;

        // FireTool broadcasts the input and calls leftClick synchronously. At this index leftClick
        // starts a new swing. The earlier sword/club window can leave a click queued after a stop.
        if (controls.TryRepeatAttack(player, weapon))
        {
            RecordSwing(position, center, withinHitbox: true);
            meleeSwing = new MeleeSwing(weapon, CanRepeat: false);
        }
    }

    private static bool IsActionBlocked(Farmer player) => player.isEating || player.canOnlyWalk
        || player.TemporaryItem is not null || Game1.activeClickableMenu is not null || Game1.fadeToBlack
        || Game1.dialogueUp || Game1.eventUp || Game1.freezeControls;

    public void Reset(Farmer player)
    {
        ReleaseFinishedShellSwing();
        controls.ReleaseFinished(player);
        slingshot.Reset();
        supplies.Reset();
        combatLocation = null;
        ClearCombatProgress();
    }

    private void ObserveCombatProgress(Point position, bool recoveredHealth)
    {
        if (combatTarget is not { } target)
            return;

        if (fight.TookDamage(target))
        {
            fight.RetriedAfterHealing = false;
            fight.RetriedAfterHitboxChange = false;
            fight.Misses = 0;
            obstructedTicks = 0;
        }
        else if (fight.Misses > 0 && fight.MovedAway(position))
        {
            fight.Misses = 0;
            obstructedTicks = 0;
        }
        else if (swingPending)
        {
            fight.Misses++;
        }

        fight.Health = target.Health;
        fight.Shell = MeleeGeometry.ShellHealth(target);
        swingPending = false;
        meleeSwing = null;

        // A successful heal buys one more attempt at a stalled fight. Re-arm it when the monster takes damage.
        if (recoveredHealth && !fight.RetriedAfterHealing && (fight.Misses > 0 || obstructedTicks > 0))
        {
            fight.RetriedAfterHealing = true;
            fight.Misses = 0;
            obstructedTicks = 0;
        }
    }

    private (SurvivalStatus Status, string? ReasonKey) TryDefend(GameLocation location, Farmer player, Point? nextRouteTile,
        ModConfig config, bool allowWeaponSpecials, Monster? focus, SObject? healingRemedy)
    {
        bool slingshotReady = slingshot.IsReady(location);
        if (location.characters.Count == 0)
        {
            obstructedTicks = 0;
            if (healingRemedy is not null && supplies.TryStartRemedy(player, healingRemedy))
                return (SurvivalStatus.Busy, null);
            return (SurvivalStatus.Ready, null);
        }

        WeaponInventory weapons = ScanWeapons(player, config.WeaponIds);
        var (hasSlingshotCandidate, hasUrgentCandidate) = ScanCandidates(location, player, nextRouteTile,
            config.PrioritizeSpecialSlimes, focus, weapons);
        try
        {
            if (meleeCandidates.Count == 0)
            {
                if (healingRemedy is not null && supplies.TryStartRemedy(player, healingRemedy))
                    return (SurvivalStatus.Busy, null);

                if (slingshotReady && hasSlingshotCandidate && TryShootAny(location, player, config, focus))
                    return (SurvivalStatus.Busy, null);

                obstructedTicks = 0;
                return (SurvivalStatus.Ready, null);
            }

            if (healingRemedy is not null)
            {
                if (hasUrgentCandidate)
                {
                    if (config.WeaponIds.Length > 0 && TryPreferredWeapon(location, player, config,
                        allowWeaponSpecials, slingshotReady: false, weapons, focus, urgentOnly: true))
                        return (SurvivalStatus.Busy, null);

                    var (urgentThreat, urgentWeapon) = FindThreat(player, allowWeaponSpecials,
                        focus, weapons, preferred: null, urgentOnly: true);
                    if (urgentThreat is { Facing: int urgentFacing } urgent && !urgent.Target.isInvincible()
                        && urgentWeapon is { } selectedUrgent && CanTryAttack(urgent, player.StandingPixel))
                    {
                        TrackTarget(urgent.Target, player.StandingPixel);
                        RetryChangedHitbox(urgent);
                        if (fight.Misses < MaximumIneffectiveSwings
                            && ((allowWeaponSpecials && MeleeGeometry.SpecialCooldown(selectedUrgent.Item) is <= 0
                                && TrySpecial(location, player, selectedUrgent, urgent))
                                || TrySwing(player, selectedUrgent, urgentFacing, urgent, special: false)))
                            return (SurvivalStatus.Busy, null);
                    }
                }

                if (supplies.TryStartRemedy(player, healingRemedy))
                    return (SurvivalStatus.Busy, null);
            }

            var (foundThreat, weapon) = FindThreat(player, allowWeaponSpecials,
                focus, weapons, preferred: null, urgentOnly: false);
            if (foundThreat is { Target: RockCrab crab } blocked && MeleeGeometry.HasClosedShell(crab) && !crab.isStickBug.Value
                && !crab.isInvincible() && player.Stamina > 2 && MeleeGeometry.CanReachMonster(location, player.TilePoint, crab))
            {
                TrackTarget(crab, player.StandingPixel);
                if (fight.Misses < MaximumIneffectiveSwings && ToolSwing.Start(controls, location, player, crab) is { } swing)
                {
                    shellSwing = swing;
                    fight.LastSwing = new SwingPosition(player.StandingPixel, blocked.Center, WithinHitbox: true);
                    swingPending = true;
                    obstructedTicks = 0;
                    return (SurvivalStatus.Busy, null);
                }
            }

            if (config.WeaponIds.Length > 0 && TryPreferredWeapon(location, player, config,
                allowWeaponSpecials, slingshotReady && hasSlingshotCandidate, weapons, focus, urgentOnly: false))
                return (SurvivalStatus.Busy, null);

            if (config.WeaponIds.Length == 0 && slingshotReady && hasSlingshotCandidate && player.CurrentTool is Slingshot held
                && SlingshotCombat.IsLoaded(held)
                && slingshot.TryShoot(location, player, held, player.CurrentToolIndex, config.PrioritizeSpecialSlimes, focus))
                return (SurvivalStatus.Busy, null);

            if (foundThreat is not { } threat)
            {
                obstructedTicks = 0;
                return (SurvivalStatus.Ready, null);
            }

            TrackTarget(threat.Target, player.StandingPixel);
            bool invincible = threat.Target.isInvincible();
            // A blocked fight gets one new window when a real hit becomes possible from the new position.
            if (!invincible)
                RetryChangedHitbox(threat);

            bool waitingForVulnerability = false;
            if (weapon is { } selected && threat.Facing is int facing && fight.Misses < MaximumIneffectiveSwings)
            {
                if (!invincible && ((allowWeaponSpecials && MeleeGeometry.SpecialCooldown(selected.Item) is <= 0
                    && TrySpecial(location, player, selected, threat))
                    || ((threat.WithinHitbox || threat.Kind != ThreatKind.Approach)
                        && TrySwing(player, selected, facing, threat, special: false))))
                    return (SurvivalStatus.Busy, null);

                waitingForVulnerability = threat.Target.invincibleCountdown > 0;
            }

            if (threat.Kind == ThreatKind.Approach)
            {
                obstructedTicks = 0;
                return (SurvivalStatus.Ready, null);
            }

            Point position = player.StandingPixel;
            if (obstructedTicks == 0 || MeleeGeometry.ManhattanDistance(position, obstructionStart) >= ObstructionProgressPixels)
            {
                obstructionStart = position;
                obstructedTicks = 0;
            }

            if (++obstructedTicks >= ObstructionGraceTicks)
            {
                if (threat.Kind == ThreatKind.RouteObstruction)
                {
                    obstructedTicks = 0;
                    return (SurvivalStatus.RouteBlocked, "status.monster-blocked");
                }

                return (SurvivalStatus.Halt, "status.monster-blocked");
            }

            return (waitingForVulnerability ? SurvivalStatus.Busy : SurvivalStatus.Ready, null);
        }
        finally
        {
            meleeCandidates.Clear();
            configuredWeapons.Clear();
        }
    }

    private WeaponInventory ScanWeapons(Farmer player, string[] weaponIds)
    {
        configuredWeapons.Clear();
        WeaponBest standard = default;
        WeaponBest bugKiller = default;
        WeaponBest crusader = default;
        int maxAddedArea = 0;
        bool hasAnyMelee = false;
        int currentSlot = player.CurrentToolIndex;
        bool hasConfigured = weaponIds.Length > 0;
        var items = player.Items;

        for (int slot = 0; slot < items.Count; slot++)
        {
            Item? item = items[slot];
            if (item is MeleeWeapon { maxDamage.Value: > 0 } melee)
            {
                hasAnyMelee = true;
                int addedArea = melee.addedAreaOfEffect.Value;
                if (addedArea > maxAddedArea)
                    maxAddedArea = addedArea;

                bool hasBugKiller = melee.hasEnchantmentOfType<BugKillerEnchantment>();
                bool hasCrusader = melee.hasEnchantmentOfType<CrusaderEnchantment>();
                standard.Add(slot, melee, currentSlot);
                if (hasBugKiller)
                    bugKiller.Add(slot, melee, currentSlot);
                if (hasCrusader)
                    crusader.Add(slot, melee, currentSlot);

                if (hasConfigured)
                {
                    string qualifiedId = melee.QualifiedItemId;
                    for (int priority = 0; priority < weaponIds.Length; priority++)
                    {
                        if (ModConfig.ItemMatches(weaponIds[priority], qualifiedId))
                            configuredWeapons.Add(new ConfiguredWeapon(priority, slot, melee, hasBugKiller, hasCrusader, IsHeldSlingshot: false));
                    }
                }
            }
            else if (hasConfigured && item is Slingshot ranged && SlingshotCombat.IsLoaded(ranged))
            {
                string qualifiedId = ranged.QualifiedItemId;
                bool isHeld = slot == currentSlot;
                for (int priority = 0; priority < weaponIds.Length; priority++)
                {
                    if (ModConfig.ItemMatches(weaponIds[priority], qualifiedId))
                        configuredWeapons.Add(new ConfiguredWeapon(priority, slot, ranged, HasBugKiller: false, HasCrusader: false, IsHeldSlingshot: isHeld));
                }
            }
        }

        if (configuredWeapons.Count > 1)
            configuredWeapons.Sort(CompareConfiguredWeapon);

        return new WeaponInventory(standard.Best, bugKiller.Best, crusader.Best, maxAddedArea, hasAnyMelee);
    }

    private (bool HasSlingshotCandidate, bool HasUrgentCandidate) ScanCandidates(GameLocation location, Farmer player,
        Point? nextRouteTile, bool prioritizeSpecialSlimes, Monster? focus, WeaponInventory weapons)
    {
        meleeCandidates.Clear();
        Rectangle playerBox = player.GetBoundingBox();
        Point playerTile = player.TilePoint;
        Rectangle? routeStep = null;
        if (!player.temporarilyInvincible && player.TemporaryPassableTiles.IsEmpty()
            && nextRouteTile is Point next && MeleeGeometry.ManhattanDistance(next, playerTile) == 1)
        {
            Rectangle box = playerBox;
            box.Offset(Navigation.TileCenter(next) - player.StandingPixel);
            routeStep = Rectangle.Union(playerBox, box);
        }

        Rectangle maxReachBox = playerBox;
        if (weapons.HasAnyMelee)
        {
            int maxReach = MeleeGeometry.BaseMeleeReach + Math.Max(0, weapons.MaxAddedArea);
            maxReachBox.Inflate(maxReach, maxReach);
        }

        int pursuitPriority = prioritizeSpecialSlimes && focus is not null ? FloorCombat.SpecialSlimePriority(focus) : 0;
        bool hasSlingshotCandidate = false;
        bool hasUrgentCandidate = false;
        var characters = location.characters;
        for (int i = 0; i < characters.Count; i++)
        {
            if (characters[i] is not Monster { Health: > 0, IsMonster: true, IsInvisible: false } monster
                || (monster is Mummy mummy && mummy.reviveTimer.Value > 0)
                || !MeleeGeometry.CanDamageNow(monster))
                continue;

            bool needsBugKiller = MeleeGeometry.RequiresBugKiller(monster);
            bool closedShell = MeleeGeometry.HasClosedShell(monster);
            bool dangerous = monster.DamageToFarmer > 0;
            int slimePriority = prioritizeSpecialSlimes ? FloorCombat.SpecialSlimePriority(monster) : 0;
            int priority = monster == focus ? int.MaxValue : slimePriority;

            if (!hasSlingshotCandidate && !needsBugKiller && !closedShell && !monster.isInvincible()
                && (dangerous || slimePriority > 0 || monster == focus))
                hasSlingshotCandidate = true;

            Rectangle monsterBox = monster.GetBoundingBox();
            bool contact = dangerous && monster.OverlapsFarmerForDamage(player);
            bool blocksRoute = routeStep is Rectangle step && step.Intersects(monsterBox) && !playerBox.Intersects(monsterBox)
                && !monster.isGlider.Value && !monster.farmerPassesThrough;
            if (!contact && !blocksRoute && (priority < pursuitPriority || (!dangerous && priority == 0)))
                continue;

            ThreatKind kind = contact ? ThreatKind.Contact : blocksRoute ? ThreatKind.RouteObstruction : ThreatKind.Approach;
            if (kind == ThreatKind.Approach)
            {
                if (!weapons.HasAnyMelee || closedShell || monster.isInvincible()
                    || !monster.TakesDamageFromHitbox(maxReachBox)
                    || !MeleeGeometry.CanReachMonster(location, playerTile, monster))
                    continue;

                meleeCandidates.Add(new ThreatCandidate(monster, monsterBox, kind, priority, needsBugKiller, ClosedShell: false, CanReach: true));
            }
            else
            {
                hasUrgentCandidate = true;
                bool canReach = MeleeGeometry.CanReachMonster(location, playerTile, monster);
                meleeCandidates.Add(new ThreatCandidate(monster, monsterBox, kind, priority, needsBugKiller, closedShell, canReach));
            }
        }

        return (hasSlingshotCandidate, hasUrgentCandidate);
    }

    private bool TryShootAny(GameLocation location, Farmer player, ModConfig config, Monster? focus)
    {
        if (config.WeaponIds.Length == 0)
            return player.CurrentTool is Slingshot held && SlingshotCombat.IsLoaded(held)
                && slingshot.TryShoot(location, player, held, player.CurrentToolIndex, config.PrioritizeSpecialSlimes, focus);

        for (int i = 0; i < configuredWeapons.Count; i++)
        {
            ConfiguredWeapon entry = configuredWeapons[i];
            if (entry.Tool is Slingshot ranged)
                // Supported slingshots share the same shot geometry and flight limits.
                return slingshot.TryShoot(location, player, ranged, entry.Slot, config.PrioritizeSpecialSlimes, focus);
        }

        return false;
    }

    private bool TryPreferredWeapon(GameLocation location, Farmer player, ModConfig config,
        bool allowWeaponSpecials, bool slingshotReady, WeaponInventory weapons, Monster? focus, bool urgentOnly)
    {
        for (int i = 0; i < configuredWeapons.Count; i++)
        {
            ConfiguredWeapon entry = configuredWeapons[i];
            if (entry.Tool is Slingshot ranged)
            {
                if (!slingshotReady)
                    continue;

                if (slingshot.TryShoot(location, player, ranged, entry.Slot, config.PrioritizeSpecialSlimes, focus))
                    return true;

                // Supported slingshots share the same shot geometry and flight limits.
                slingshotReady = false;
                continue;
            }

            if (entry.Tool is not MeleeWeapon melee)
                continue;

            var (target, _) = FindThreat(player, allowWeaponSpecials, focus, weapons, entry, urgentOnly);
            if (target is not { Facing: int facing } threat)
                continue;

            var weapon = new Weapon(entry.Slot, melee);
            TrackTarget(threat.Target, player.StandingPixel);
            RetryChangedHitbox(threat);
            if (allowWeaponSpecials && MeleeGeometry.SpecialCooldown(melee) is int cooldown
                && (cooldown <= 0 ? TrySpecial(location, player, weapon, threat)
                    : config.SwitchWeaponsForSpecials && TryBackupSpecial(location, player, i + 1, entry.Priority + 1, entry.HasCrusader, threat)))
                return true;

            if (threat.WithinHitbox && TrySwing(player, weapon, facing, threat, special: false))
                return true;
        }

        return false;
    }

    private bool TryBackupSpecial(GameLocation location, Farmer player, int startIndex, int firstBackup,
        bool primaryHasCrusader, Threat threat)
    {
        bool needsBugKiller = MeleeGeometry.RequiresBugKiller(threat.Target);
        bool needsCrusader = threat.Target is Mummy && primaryHasCrusader;
        Rectangle playerBox = player.GetBoundingBox();
        Rectangle targetBox = threat.Target.GetBoundingBox();
        bool canGuard = MeleeWeapon.defenseCooldown <= 0 && player.CanBeDamaged();

        for (int i = startIndex; i < configuredWeapons.Count; i++)
        {
            ConfiguredWeapon entry = configuredWeapons[i];
            if (entry.Priority < firstBackup || entry.Tool is not MeleeWeapon melee)
                continue;

            if (MeleeGeometry.SpecialCooldown(melee) is not <= 0
                || (needsBugKiller && !entry.HasBugKiller)
                || (needsCrusader && !entry.HasCrusader)
                || !MeleeGeometry.WithinMeleeReach(melee, playerBox, threat.Target))
                continue;

            Threat backup = AimMelee(player, playerBox, threat.Target, targetBox, threat.Kind, melee, canGuard);
            if (TrySpecial(location, player, new Weapon(entry.Slot, melee), backup))
                return true;
        }

        return false;
    }

    private bool TrySpecial(GameLocation location, Farmer player, Weapon weapon, Threat threat) =>
        threat.Facing is int facing && (threat.Guard || MeleeGeometry.WantsOffensiveSpecial(location, player, weapon.Item, threat.Target, threat.WithinHitbox))
        && TrySwing(player, weapon, facing, threat, special: true);

    private bool TrySwing(Farmer player, Weapon weapon, int facing, Threat threat, bool special)
    {
        if (!controls.TryStartAttack(player, weapon.Slot, weapon.Item, facing, special))
            return false;

        RecordSwing(player.StandingPixel, threat.Center, threat.WithinHitbox);
        meleeSwing = special ? null : new MeleeSwing(weapon.Item, CanRepeat: true);
        return true;
    }

    private void RecordSwing(Point position, Point center, bool withinHitbox)
    {
        fight.LastSwing = new SwingPosition(position, center, withinHitbox);
        swingPending = true;
        obstructedTicks = 0;
    }

    private FightProgress PreviousFight(Monster target) =>
        target == combatTarget ? fight : inactiveFights.GetValueOrDefault(target);

    private bool CanTryAttack(Threat threat, Point position)
    {
        var previous = PreviousFight(threat.Target);
        return previous.Misses < MaximumIneffectiveSwings || previous.TookDamage(threat.Target)
            || previous.MovedAway(position) || previous.CanRetryChangedHitbox(threat);
    }

    private void RetryChangedHitbox(Threat threat)
    {
        if (fight.Misses < MaximumIneffectiveSwings || !fight.CanRetryChangedHitbox(threat))
            return;

        fight.RetriedAfterHitboxChange = true;
        fight.Misses = 0;
        obstructedTicks = 0;
    }

    private void TrackTarget(Monster target, Point position)
    {
        if (target == combatTarget)
            return;

        if (combatTarget is { Health: > 0 } previous && fight.HasHistory)
            inactiveFights[previous] = fight;

        combatTarget = target;
        obstructedTicks = 0;
        swingPending = false;
        meleeSwing = null;
        if (inactiveFights.Remove(target, out fight))
            ObserveCombatProgress(position, recoveredHealth: false);
        else
            fight = new FightProgress(target);
    }

    private void ClearCombatProgress()
    {
        combatTarget = null;
        fight = default;
        inactiveFights.Clear();
        meleeCandidates.Clear();
        configuredWeapons.Clear();
        swingPending = false;
        meleeSwing = null;
        projectileSidestep = null;
        obstructedTicks = 0;
    }

    private void ReleaseFinishedShellSwing()
    {
        if (shellSwing is { } swing && swing.ReleaseIfComplete())
            shellSwing = null;
    }

    private (Threat? Target, Weapon? Weapon) FindThreat(Farmer player,
        bool allowWeaponSpecials, Monster? focus, WeaponInventory weapons, ConfiguredWeapon? preferred, bool urgentOnly)
    {
        Rectangle playerBox = player.GetBoundingBox();
        Vector2 playerCenter = Utility.PointToVector2(playerBox.Center);
        bool canGuard = allowWeaponSpecials && MeleeWeapon.defenseCooldown <= 0 && player.CanBeDamaged();

        Threat? closest = null;
        Weapon? closestWeapon = null;
        float closestDistance = float.PositiveInfinity;
        int closestPriority = 0;

        for (int i = 0; i < meleeCandidates.Count; i++)
        {
            ThreatCandidate candidate = meleeCandidates[i];
            if (urgentOnly && candidate.Kind == ThreatKind.Approach)
                continue;

            Monster monster = candidate.Monster;
            Weapon? weapon;
            if (preferred is { } configured)
            {
                if ((candidate.NeedsBugKiller && !configured.HasBugKiller)
                    || (monster is Mummy && weapons.Crusader is not null && !configured.HasCrusader))
                    continue;

                weapon = new Weapon(configured.Slot, (MeleeWeapon)configured.Tool);
            }
            else if (candidate.NeedsBugKiller)
            {
                if (weapons.BugKiller is null)
                    continue;

                weapon = weapons.BugKiller;
            }
            else
            {
                weapon = monster is Mummy ? weapons.Crusader ?? weapons.Standard : weapons.Standard;
            }

            if ((preferred is not null || candidate.Kind == ThreatKind.Approach) && (weapon is not { } armed
                || monster.isInvincible() || !MeleeGeometry.WithinMeleeReach(armed.Item, playerBox, monster)))
                continue;

            Threat threat = !candidate.ClosedShell && weapon is { } selected && candidate.CanReach
                ? AimMelee(player, playerBox, monster, candidate.Box, candidate.Kind, selected.Item, canGuard)
                : new Threat(monster, candidate.Kind, null, null, false, candidate.Box.Center);

            if (preferred is not null && ((!threat.WithinHitbox && !threat.Guard) || !CanTryAttack(threat, player.StandingPixel)))
                continue;

            if (candidate.Kind == ThreatKind.Approach && threat.Facing is null)
                continue;

            float distance = monster == focus ? -1f
                : Vector2.DistanceSquared(playerCenter, Utility.PointToVector2(candidate.Box.Center));
            // Keep a real obstruction in view, but let targets we can attack take priority.
            if (closest is not { } best || (threat.Facing.HasValue != best.Facing.HasValue
                ? threat.Facing.HasValue
                : candidate.Kind < best.Kind || (candidate.Kind == best.Kind && (candidate.Priority > closestPriority
                    || (candidate.Priority == closestPriority && distance < closestDistance)))))
            {
                closest = threat;
                closestWeapon = weapon;
                closestDistance = distance;
                closestPriority = candidate.Priority;
            }
        }

        return (closest, closestWeapon);
    }

    private Threat AimMelee(Farmer player, Rectangle playerBox, Monster monster, Rectangle monsterBox,
        ThreatKind kind, MeleeWeapon weapon, bool canGuard)
    {
        int toward = player.getGeneralDirectionTowards(monsterBox.Center.ToVector2(), useTileCalculations: false);
        var swing = MeleeGeometry.FindSwing(weapon, playerBox, monster, toward);
        // A guard without damage must give normal attacks or movement a chance to make progress.
        bool guard = canGuard && weapon.type.Value == MeleeWeapon.defenseSword && MeleeGeometry.SpecialCooldown(weapon) is not null
            && monster.DamageToFarmer > 0 && !monster.isInvincible() && swing?.Frame != 0
            && (kind == ThreatKind.Contact || MeleeGeometry.PredictsContact(playerBox, monster, monsterBox))
            && CanTryGuard(monster, player.StandingPixel);
        int? facing = guard ? toward : swing?.Facing ?? (kind != ThreatKind.Approach ? toward : null);
        return new Threat(monster, kind, facing, swing?.Frame, guard, monsterBox.Center);
    }

    private bool CanTryGuard(Monster target, Point position)
    {
        var previous = PreviousFight(target);
        return previous.Misses == 0 || previous.TookDamage(target) || previous.MovedAway(position);
    }

    private static Weapon? FindNonScytheWeapon(Farmer player)
    {
        Weapon? held = null;
        Weapon? strongest = null;
        int currentSlot = player.CurrentToolIndex;
        var items = player.Items;
        for (int slot = 0; slot < items.Count; slot++)
        {
            if (items[slot] is not MeleeWeapon weapon || weapon.maxDamage.Value <= 0 || weapon.isScythe())
                continue;

            var candidate = new Weapon(slot, weapon);
            if (slot == currentSlot)
                held = candidate;
            if (strongest is not { } best || MeleeGeometry.DamageScore(weapon) > MeleeGeometry.DamageScore(best.Item))
                strongest = candidate;
        }

        return held ?? strongest;
    }

    internal static int ShellHealth(Monster? monster) => MeleeGeometry.ShellHealth(monster);

    internal static bool HasClosedShell(Monster monster) => MeleeGeometry.HasClosedShell(monster);

    internal static bool CanSwingFrom(MeleeWeapon weapon, Rectangle wielder, Monster monster) =>
        MeleeGeometry.CanSwingFrom(weapon, wielder, monster);

    internal static bool CanReachMonster(GameLocation location, Point playerTile, Monster monster, bool allowDistantTarget = false) =>
        MeleeGeometry.CanReachMonster(location, playerTile, monster, allowDistantTarget);

    internal static bool HasBugKiller(Farmer player) => MeleeGeometry.HasBugKiller(player);
}
