using Anvil.API;
using Anvil.Services;
using NLog;
using NWN.Core;

namespace AmiaReforged.PwEngine.Features.WorldEngine.Subsystems.Economy.Implementation.Shops.PlayerStalls;

public interface IPlayerStallAppearanceUpdater
{
    Task UpdateAsync(string areaResRef, string dbTag, string newName, bool isClaimed);
}

[ServiceBinding(typeof(IPlayerStallAppearanceUpdater))]
public sealed class PlayerStallAppearanceUpdater : IPlayerStallAppearanceUpdater
{
    private static readonly Logger Log = LogManager.GetCurrentClassLogger();

    public async Task UpdateAsync(string areaResRef, string dbTag,
        string newName, bool isClaimed)
    {
        try
        {
            await NwTask.SwitchToMainThread();
            const string nwnStallTag = "engine_player_stall";
            const string dbTagLocalVar = "engine_player_stall_dbtag";
            const string claimedVfxTag = "stall_claimed_vfx";

            // Search by the actual NWN object tag, then filter by area and local variable
            NwPlaceable? placeable = NwObject.FindObjectsWithTag<NwPlaceable>(nwnStallTag)
                .FirstOrDefault(p =>
                {
                    if (p.Area == null || !string.Equals(p.Area.ResRef, areaResRef, StringComparison.OrdinalIgnoreCase))
                        return false;

                    LocalVariableString dbTagVar = p.GetObjectVariable<LocalVariableString>(dbTagLocalVar);
                    return string.Equals(dbTagVar.Value, dbTag, StringComparison.OrdinalIgnoreCase);
                });

            if (placeable != null && placeable.IsValid)
            {
                // Rename the placeable
                NWScript.SetName(placeable, newName);

                // Remove existing VFX with the claimed tag
                foreach (Effect effect in placeable.ActiveEffects.ToArray())
                {
                    if (effect.Tag == claimedVfxTag)
                    {
                        placeable.RemoveEffect(effect);
                    }
                }

                // Apply VFX if claimed
                if (isClaimed)
                {
                    Effect vfx = Effect.VisualEffect(VfxType.DurAuraCyan);
                    vfx.Tag = claimedVfxTag;
                    vfx.DurationType = EffectDuration.Permanent;
                    NWScript.ApplyEffectToObject(NWScript.DURATION_TYPE_PERMANENT, vfx, placeable);

                    Log.Info(
                        "Applied claimed VFX to stall placeable (NWN tag: {NwnTag}, DB tag: {DbTag}) in area {AreaResRef}, renamed to '{NewName}'.",
                        nwnStallTag, dbTag, areaResRef, newName);
                }
                else
                {
                    Log.Info(
                        "Removed claimed VFX from stall placeable (NWN tag: {NwnTag}, DB tag: {DbTag}) in area {AreaResRef}, renamed to '{NewName}'.",
                        nwnStallTag, dbTag, areaResRef, newName);
                }
            }
            else
            {
                Log.Warn(
                    "Could not find stall placeable (NWN tag: {NwnTag}, DB tag: {DbTag}) in area {AreaResRef} to update appearance.",
                    nwnStallTag, dbTag, areaResRef);
            }
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Failed to update stall placeable appearance (DB tag: {DbTag}) in area {AreaResRef}.",
                dbTag, areaResRef);
        }
    }
}
