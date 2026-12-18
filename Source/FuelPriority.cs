using System;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;

namespace HSKFuelPriority;

// Player-set fuel priority per building. Auto keeps the role FuelReserve derives from the building type.
// High: never held back by the reserve and refueled first. Normal: ordinary refueling, not part of the reserve.
// Low: waits while fuel is reserved, like a craft bench.
public enum FuelLevel { Auto, High, Normal, Low }

// Levels are stored by thing id in a game component, so buildings keep no extra data of their own.
public class FuelPriorityGame : GameComponent
{
    Dictionary<int, FuelLevel> levels = new();
    List<int> keys; List<FuelLevel> values;

    public FuelPriorityGame(Game game) { }

    public static FuelPriorityGame Get => Current.Game?.GetComponent<FuelPriorityGame>();
    public static bool AnyHigh { get; private set; }

    public FuelLevel Of(Thing t) => t != null && levels.TryGetValue(t.thingIDNumber, out var l) ? l : FuelLevel.Auto;

    public void Set(Thing t, FuelLevel level)
    {
        if (level == FuelLevel.Auto) levels.Remove(t.thingIDNumber);
        else levels[t.thingIDNumber] = level;
        Changed();
    }

    void Changed()
    {
        AnyHigh = levels.Values.Any(l => l == FuelLevel.High);
        FuelReserve.ResetCache();
    }

    public override void ExposeData()
    {
        Scribe_Collections.Look(ref levels, "levels", LookMode.Value, LookMode.Value, ref keys, ref values);
        if (Scribe.mode == LoadSaveMode.PostLoadInit) { levels ??= new(); Changed(); }
    }

    public override void FinalizeInit() => Changed();
}

public class Command_FuelPriority : Command_Action
{
    public Command_FuelPriority(Thing thing)
    {
        var level = FuelPriorityGame.Get?.Of(thing) ?? FuelLevel.Auto;
        defaultLabel = "HSKFP_Label".Translate(FuelPriority.LevelLabel(thing, level));
        defaultDesc = "HSKFP_Desc".Translate();
        icon = FuelPriority.Icon;
        groupKeyIgnoreContent = 784521903;          // group across buildings whatever their current level
        alsoClickIfOtherInGroupClicked = false;     // one menu sets every selected building
        action = () => Find.WindowStack.Add(new FloatMenu(Enum.GetValues(typeof(FuelLevel)).Cast<FuelLevel>()
            .Select(l => new FloatMenuOption(FuelPriority.LevelLabel(thing, l).CapitalizeFirst(), () =>
            {
                foreach (var t in Find.Selector.SelectedObjects.OfType<Thing>().Where(FuelPriority.Eligible))
                    FuelPriorityGame.Get?.Set(t, l);
            })).ToList()));
    }
}

[StaticConstructorOnStartup]
public static class FuelPriority
{
    public static readonly Texture2D Icon = ContentFinder<Texture2D>.Get("UI/Commands/SetTargetFuelLevel");

    static FuelPriority()
    {
        try
        {
            var h = new Harmony("mmortall.hsk.fuelpriority.levels");
            h.Patch(AccessTools.Method(typeof(ThingWithComps), nameof(ThingWithComps.GetGizmos)),
                postfix: new HarmonyMethod(typeof(FuelPriority), nameof(Gizmos)));
            h.Patch(AccessTools.Method(typeof(ThingWithComps), nameof(ThingWithComps.GetInspectString)),
                postfix: new HarmonyMethod(typeof(FuelPriority), nameof(Inspect)));
            h.Patch(AccessTools.PropertyGetter(typeof(WorkGiver_Scanner), nameof(WorkGiver_Scanner.Prioritized)),
                postfix: new HarmonyMethod(typeof(FuelPriority), nameof(Prioritized)));
            h.Patch(AccessTools.Method(typeof(WorkGiver_Scanner), nameof(WorkGiver_Scanner.GetPriority), new[] { typeof(Pawn), typeof(TargetInfo) }),
                postfix: new HarmonyMethod(typeof(FuelPriority), nameof(Priority)));
        }
        catch (Exception e) { Log.Error("[HSK-FuelPriority] priority patch failed: " + e); }
    }

    public static bool Eligible(Thing t) => t is Building && t.Faction == Faction.OfPlayer && t.TryGetComp<CompRefuelable>() != null;

    public static FuelLevel Of(Thing t) => FuelPriorityGame.Get?.Of(t) ?? FuelLevel.Auto;

    // The role the reserve logic uses: the player's choice, or the one derived from the building type.
    public static FuelRole Role(Thing t) => Of(t) switch
    {
        FuelLevel.High => FuelRole.Priority,
        FuelLevel.Normal => FuelRole.Other,
        FuelLevel.Low => FuelRole.Craft,
        _ => FuelReserve.RoleOf(t.def)
    };

    static FuelLevel AutoLevel(ThingDef d) => FuelReserve.RoleOf(d) switch
    {
        FuelRole.Priority => FuelLevel.High,
        FuelRole.Craft => FuelLevel.Low,
        _ => FuelLevel.Normal
    };

    public static string LevelLabel(Thing t, FuelLevel l) => l == FuelLevel.Auto
        ? "HSKFP_AutoIs".Translate(("HSKFP_" + AutoLevel(t.def)).Translate().ToString()).ToString()
        : ("HSKFP_" + l).Translate().ToString();

    static IEnumerable<Gizmo> Gizmos(IEnumerable<Gizmo> __result, ThingWithComps __instance)
    {
        foreach (var g in __result) yield return g;
        if (Eligible(__instance)) yield return new Command_FuelPriority(__instance);
    }

    static void Inspect(ThingWithComps __instance, ref string __result)
    {
        if (!Eligible(__instance) || !__instance.Spawned) return;
        string line = "HSKFP_Label".Translate(LevelLabel(__instance, Of(__instance)));
        var why = FuelReserve.BlockReason(__instance);
        if (why != null) line += "\n" + "HSKFP_Waiting".Translate(why);
        __result = __result.NullOrEmpty() ? line : __result.TrimEnd() + "\n" + line;
    }

    // A refuel scan picks the best priority first only while some building is set to High; otherwise it stays vanilla (closest first).
    static void Prioritized(WorkGiver_Scanner __instance, ref bool __result)
    {
        if (!__result && FuelPriorityGame.AnyHigh && __instance is WorkGiver_Refuel) __result = true;
    }

    static void Priority(WorkGiver_Scanner __instance, TargetInfo t, ref float __result)
    {
        if (__instance is WorkGiver_Refuel && FuelPriorityGame.AnyHigh) __result = Of(t.Thing) == FuelLevel.High ? 1f : 0f;
    }
}
