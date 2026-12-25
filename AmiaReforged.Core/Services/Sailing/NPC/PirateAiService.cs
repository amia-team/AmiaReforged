using AmiaReforged.Core.Models.Sailing;
using Anvil.Services;
using NLog;

namespace AmiaReforged.Core.Services.Sailing;

public enum PirateCombatState { Idle, Acquire, Pursue, Position, Attack, Disengage, Boarding, Flee, Return }

[ServiceBinding(typeof(PirateAiService))]
public sealed class PirateAiService(ShipNavigationService navigation, ShipCombatService combat, HostileBoardingService? boarding = null,
    DeckRaidService? raids = null, ShipRoutePlannerService? planner = null, ShipObstacleService? obstacles = null,
    ShipStatePersistenceService? persistence = null, IslandService? islands = null)
{
    /// <summary>A sunk pirate comes back this long after it went down, repaired, at its home spot.</summary>
    public static readonly TimeSpan RespawnAfter = TimeSpan.FromMinutes(30);
    /// <summary>It waits while any player ship is this close to its home spot, so it never appears on top of anyone.</summary>
    public const float RespawnClearance = OceanContactService.RevealRange;
    private readonly Dictionary<string, DateTime> _sunkAt = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (float X, float Y)> _home = new(StringComparer.Ordinal);
    public DateTime? SunkAt(ShipState pirate) => _sunkAt.TryGetValue(pirate.ShipId, out var at) ? at : null;

    /// <summary>Where a pirate respawns: its configured contact spot (Black Fang), else where the AI first saw it afloat.</summary>
    public (float X, float Y)? Home(ShipState pirate) => _home.TryGetValue(pirate.ShipId, out var home) ? home : null;

    public static bool RespawnDue(DateTime sunkAt, DateTime now) => now - sunkAt >= RespawnAfter;
    public static bool HomeClear(float x, float y, string area, IEnumerable<ShipState> ships) => !ships.Any(s =>
        s.ShipType == ShipType.Player && s.IsActiveWorld && string.Equals(s.AreaResRef, area, StringComparison.OrdinalIgnoreCase) &&
        MathF.Sqrt(MathF.Pow(s.X - x, 2) + MathF.Pow(s.Y - y, 2)) <= RespawnClearance);

    /// <summary>Called for a disabled pirate each tick: starts its timer, and when due (and home is clear) refloats it at home.</summary>
    private bool TryRespawn(ShipState pirate, ShipState[] ships, DateTime now)
    {
        if (!_sunkAt.TryGetValue(pirate.ShipId, out var sunk)) { _sunkAt[pirate.ShipId] = now; return false; }
        if (!RespawnDue(sunk, now)) return false;
        var (x, y) = Home(pirate) ?? (pirate.X, pirate.Y);
        if (!HomeClear(x, y, pirate.AreaResRef, ships)) return false;
        navigation.CancelNavigation(pirate);
        pirate.X = x; pirate.Y = y; pirate.Underway = false;
        pirate.RepairHull(pirate.MaximumHull);
        _sunkAt.Remove(pirate.ShipId);
        _decisions.Remove(pirate);
        raids?.TakePirateOutcome(pirate); // A raid that ended while it lay sunk is old news.
        _ = persistence?.SaveState(pirate);
        Log.Info("{0} has been refloated at ({1}, {2}).", pirate.ShipName, x, y);
        return true;
    }

    private void RememberHome(ShipState pirate)
    {
        if (_home.ContainsKey(pirate.ShipId)) return;
        var fang = OceanContactService.CreateBlackFang();
        _home[pirate.ShipId] = pirate.ShipId == fang.Id ? (fang.X, fang.Y) : (pirate.X, pirate.Y);
    }

    private const float DetectionRange = 80f;
    /// <summary>Pursuit re-plans its chart course this often as the target moves.</summary>
    public static readonly TimeSpan ReplanInterval = TimeSpan.FromSeconds(5);
    /// <summary>After a raid ends the pirate sails this far away from its victim, for at most FleeTime.</summary>
    public const float FleeDistance = 60f;
    public static readonly TimeSpan FleeTime = TimeSpan.FromSeconds(90);
    private sealed class Decision
    {
        public ShipState? Target { get; set; }
        public PirateCombatState State { get; set; }
        public DateTime NextPlan { get; set; }
        public DateTime FleeUntil { get; set; }
        /// <summary>Ships this pirate has raided, left alone until the time given.</summary>
        public Dictionary<string, DateTime> Spared { get; } = new(StringComparer.Ordinal);
    }
    private readonly Dictionary<ShipState, Decision> _decisions = new();
    private static readonly Logger Log = LogManager.GetCurrentClassLogger();
    public PirateCombatState GetState(ShipState pirate) => _decisions.GetValueOrDefault(pirate)?.State ?? PirateCombatState.Idle;
    public ShipState? GetTarget(ShipState pirate) => _decisions.GetValueOrDefault(pirate)?.Target;

    public async Task UpdatePirates(IReadOnlyCollection<ShipState> ships)
    {
        ShipState[] fleet = ships.ToArray();
        foreach (ShipState removed in _decisions.Keys.Where(s => !fleet.Contains(s)).ToArray()) _decisions.Remove(removed);
        foreach (ShipState pirate in fleet.Where(s => s.ShipType == ShipType.Pirate))
            try { await UpdatePirate(pirate, fleet); }
            catch (Exception ex) { Log.Error(ex, "Pirate decision failed for {0}.", pirate.ShipId); }
    }

    /// <summary>
    /// Deck raids on: chase the target around islands (chart planner), fire when the guns bear, and board it
    /// within OceanContactService.BoardRange (range alone triggers it). The pirate holds beside the ship while its raiders are aboard,
    /// then flees whatever the outcome. It can still be shot and sunk the whole time.
    /// </summary>
    private async Task UpdatePirate(ShipState pirate, ShipState[] ships)
    {
        DateTime now = DateTime.UtcNow;
        RememberHome(pirate);
        // Sunk: wait out the respawn timer, then come back repaired at home.
        if (pirate.IsDisabled && ShipActionRules.IsActive(pirate) && pirate.HelmsmanPCKey == null && !(raids?.IsRaiding(pirate) ?? false))
        { if (!TryRespawn(pirate, ships, now)) { navigation.CancelNavigation(pirate); pirate.Underway = false; if (_decisions.TryGetValue(pirate, out var sunk)) { sunk.Target = null; sunk.State = PirateCombatState.Disengage; } return; } }
        else _sunkAt.Remove(pirate.ShipId); // Repaired some other way.
        if (raids == null) { await UpdatePirateGunsOnly(pirate, ships); return; }
        if (boarding?.IsShipEngaged(pirate) == true) return;
        if (!_decisions.TryGetValue(pirate, out Decision? decision)) _decisions[pirate] = decision = new();
        if (!ShipActionRules.IsActive(pirate) || pirate.IsDisabled || pirate.HelmsmanPCKey != null)
        { navigation.CancelNavigation(pirate); pirate.Underway = false; decision.Target = null; decision.State = PirateCombatState.Disengage; return; }
        if (raids.IsRaiding(pirate))
        { navigation.CancelNavigation(pirate); pirate.Underway = false; decision.State = PirateCombatState.Boarding; return; }
        if (raids.TakePirateOutcome(pirate) != DeckRaidOutcome.None)
        {
            ShipState? victim = decision.Target;
            if (victim != null) decision.Spared[victim.ShipId] = now + DeckRaidBook.Cooldown;
            decision.Target = null;
            decision.State = PirateCombatState.Flee;
            decision.FleeUntil = now + FleeTime;
            Flee(pirate, victim);
            return;
        }
        if (decision.State == PirateCombatState.Flee)
        {
            if (now < decision.FleeUntil && navigation.IsNavigating(pirate)) return;
            navigation.CancelNavigation(pirate); pirate.Underway = false;
            decision.State = PirateCombatState.Idle;
        }
        foreach (string spared in decision.Spared.Where(s => now >= s.Value).Select(s => s.Key).ToArray()) decision.Spared.Remove(spared);
        if (decision.Target == null || !ships.Contains(decision.Target) || !StillChasing(pirate, decision.Target) || InPort(decision.Target))
        {
            // On its way home it keeps its course until it sights someone.
            if (decision.State != PirateCombatState.Return) { navigation.CancelNavigation(pirate); decision.State = PirateCombatState.Acquire; }
            decision.Target = ships.Where(s => Eligible(pirate, s) && !InPort(s) && !decision.Spared.ContainsKey(s.ShipId))
                .OrderBy(s => ShipActionRules.Distance(pirate, s)).ThenBy(s => s.ShipId, StringComparer.Ordinal).FirstOrDefault();
            if (decision.Target == null) { SailHome(pirate, decision, now); return; }
            navigation.CancelNavigation(pirate);
            decision.State = PirateCombatState.Acquire;
            decision.NextPlan = default;
        }
        ShipState target = decision.Target;
        float distance = ShipActionRules.Distance(pirate, target);
        if (distance <= OceanContactService.BoardRange)
        {
            navigation.CancelNavigation(pirate); pirate.Underway = false;
            if (raids.StartPirateRaid(pirate, target)) { decision.State = PirateCombatState.Boarding; return; }
            // The ship was raided moments ago (cooldown): stay alongside and keep firing.
        }
        else
        {
            decision.State = PirateCombatState.Pursue;
            if (!navigation.IsNavigating(pirate) || now >= decision.NextPlan)
            {
                decision.NextPlan = now + ReplanInterval;
                SailTo(pirate, target.X, target.Y, target.Z);
            }
            pirate.Underway = true;
        }
        // Guns fire whenever they bear, chasing or alongside; a disabled target is boarded, not shot.
        ShipWeapon weapon = combat.GetWeapon(pirate.WeaponResRef);
        if (!target.IsDisabled && distance <= weapon.MaxRange && ShipActionRules.InFiringArc(pirate, target, weapon))
        {
            if (decision.State != PirateCombatState.Pursue) decision.State = PirateCombatState.Attack;
            await combat.TryNpcAttack(pirate, target);
        }
    }

    /// <summary>Ports are safe: a ship within docking range of one is neither chased, shot at nor raided.</summary>
    private bool InPort(ShipState ship) => islands?.GetIslands().Any(i => ShipDisembarkRules.InDockRange(ship, i)) == true;

    /// <summary>Close enough to its home spot to stop and wait there.</summary>
    public const float HomeRadius = 3f;

    /// <summary>Nobody to chase: go back to the home spot and wait there, so it never camps where a chase ended.</summary>
    private void SailHome(ShipState pirate, Decision decision, DateTime now)
    {
        var (x, y) = Home(pirate) ?? (pirate.X, pirate.Y);
        if (MathF.Sqrt(MathF.Pow(pirate.X - x, 2) + MathF.Pow(pirate.Y - y, 2)) <= HomeRadius)
        { navigation.CancelNavigation(pirate); decision.State = PirateCombatState.Idle; return; }
        decision.State = PirateCombatState.Return;
        if (navigation.IsNavigating(pirate) || now < decision.NextPlan) return;
        decision.NextPlan = now + ReplanInterval;
        SailTo(pirate, x, y, pirate.Z);
    }

    /// <summary>A target stays chased while it is a player ship in the same sea and in detection range, disabled or not.</summary>
    private static bool StillChasing(ShipState pirate, ShipState target) =>
        target.ShipType == ShipType.Player && !target.IsHidden(DateTime.UtcNow) && ShipActionRules.CanInteract(pirate, target) &&
        ShipActionRules.Distance(pirate, target) <= DetectionRange;

    /// <summary>Chart-planned course around traced land; straight steering if no chart course is possible.</summary>
    private void SailTo(ShipState pirate, float x, float y, float z)
    {
        if (planner != null && obstacles != null &&
            planner.BuildChartRoute(pirate, new ChartPoint(x, y), obstacles) is { } route)
        { navigation.SetRoute(pirate, route); return; }
        navigation.SetDestination(pirate, pirate.AreaResRef, x, y, z);
    }

    /// <summary>Away from the victim (or straight on if there is none), the first of eight directions with open water.</summary>
    private void Flee(ShipState pirate, ShipState? victim)
    {
        navigation.CancelNavigation(pirate);
        float dx = victim == null ? 1 : pirate.X - victim.X, dy = victim == null ? 0 : pirate.Y - victim.Y;
        float length = MathF.Sqrt(dx * dx + dy * dy);
        float angle = length < 0.01f ? 0 : MathF.Atan2(dy, dx);
        for (int i = 0; i < 8; i++)
        {
            // Straight away first, then 45, -45, 90, -90 ... degrees off it.
            float turn = (i + 1) / 2 * MathF.PI / 4 * (i % 2 == 0 ? 1 : -1);
            float x = pirate.X + MathF.Cos(angle + turn) * FleeDistance, y = pirate.Y + MathF.Sin(angle + turn) * FleeDistance;
            if (!NauticalChartGeometry.InWorld(x, y) || obstacles?.CanMoveTo(pirate.AreaResRef, x, y) == false) continue;
            SailTo(pirate, x, y, pirate.Z);
            pirate.Underway = true;
            return;
        }
        pirate.Underway = false;
    }

    /// <summary>The original behaviour (guns only, no boarding), used when deck raids are unavailable.</summary>
    private async Task UpdatePirateGunsOnly(ShipState pirate, ShipState[] ships)
    {
        // The already-stopped NPC stays engaged on deck, including a resolved encounter.
        if (boarding?.IsShipEngaged(pirate) == true) return;
        if (!_decisions.TryGetValue(pirate, out Decision? decision)) _decisions[pirate] = decision = new();
        if (!ShipActionRules.IsActive(pirate) || pirate.IsDisabled || pirate.HelmsmanPCKey != null)
        { navigation.CancelNavigation(pirate); decision.Target = null; decision.State = PirateCombatState.Disengage; return; }
        if (decision.Target == null || !ships.Contains(decision.Target) || !Eligible(pirate, decision.Target))
        {
            navigation.CancelNavigation(pirate);
            decision.State = PirateCombatState.Acquire;
            decision.Target = ships.Where(s => Eligible(pirate, s)).OrderBy(s => ShipActionRules.Distance(pirate, s))
                .ThenBy(s => s.ShipId, StringComparer.Ordinal).FirstOrDefault();
            if (decision.Target == null) { decision.State = PirateCombatState.Idle; return; }
        }
        ShipState target = decision.Target;
        ShipWeapon weapon = combat.GetWeapon(pirate.WeaponResRef);
        float distance = ShipActionRules.Distance(pirate, target);
        if (distance > weapon.MaxRange)
        {
            decision.State = PirateCombatState.Pursue;
            if (!navigation.IsNavigating(pirate) || pirate.DestinationAreaResRef != target.AreaResRef ||
                MathF.Abs(pirate.DestinationX - target.X) > 2 || MathF.Abs(pirate.DestinationY - target.Y) > 2)
                navigation.SetDestination(pirate, target.AreaResRef, target.X, target.Y, target.Z);
            pirate.Underway = true;
            return;
        }
        navigation.CancelNavigation(pirate);
        if (!ShipActionRules.InFiringArc(pirate, target, weapon))
        {
            decision.State = PirateCombatState.Position;
            // Choose the closest valid heading, with enum order breaking ties deterministically.
            pirate.Heading = Enum.GetValues<Heading>().OrderBy(h => TurnDistance(pirate.Heading, h))
                .First(h => Fits(pirate, target, weapon, h));
            return;
        }
        decision.State = PirateCombatState.Attack;
        ShipCombatService.ShipAttackResult result = await combat.TryNpcAttack(pirate, target);
        if (result.Success && result.TargetDisabled)
        { decision.Target = null; decision.State = PirateCombatState.Disengage; }
    }

    private static bool Eligible(ShipState pirate, ShipState target) =>
        target.ShipType == ShipType.Player && !string.IsNullOrWhiteSpace(target.HelmsmanPCKey) &&
        !target.IsDisabled && !target.IsHidden(DateTime.UtcNow) && ShipActionRules.CanInteract(pirate, target) &&
        ShipActionRules.Distance(pirate, target) <= DetectionRange;
    private static int TurnDistance(Heading a, Heading b)
    { int difference = Math.Abs((int)a - (int)b); return Math.Min(difference, 8 - difference); }
    private static bool Fits(ShipState pirate, ShipState target, ShipWeapon weapon, Heading heading)
    {
        Heading previous = pirate.Heading;
        try { pirate.Heading = heading; return ShipActionRules.InFiringArc(pirate, target, weapon); }
        finally { pirate.Heading = previous; }
    }
}
