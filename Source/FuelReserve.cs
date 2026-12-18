using System;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using RimWorld;
using Verse;
using Verse.AI;
namespace HSKFuelPriority;
// Fuel goes to kitchen, medicine and climate first, craft last.
// A craft bench (work table with no meal or medicine recipe; drug recipes do not count) is not auto-refueled when that would
// leave less of its fuel on the map than one refill of every priority building that burns the same fuel.
// Priority: work tables that cook food or make medicine (stoves, campfires, grills) and non-workbench buildings
// that heat or cool (heaters, fireplaces, coolers). Everything else (generators, lamps) is not touched.
// A forced (right-click) refuel is never blocked.
public enum FuelRole { Other, Priority, Craft }
[StaticConstructorOnStartup]
public static class FuelReserve {
 static readonly Type SkComp=AccessTools.TypeByName("SK.CompFueled");
 static readonly AccessTools.FieldRef<object,ThingFilter> SkFilter=SkComp==null?null:AccessTools.FieldRefAccess<ThingFilter>(SkComp,"filterFuelCurrent");
 static readonly AccessTools.FieldRef<object,ThingDef> SkCurrent=SkComp==null?null:AccessTools.FieldRefAccess<ThingDef>(SkComp,"currentFuelDef");
 static readonly Func<object,int> SkNeed=SkComp==null?null:(c=>(int)AccessTools.Method(SkComp,"GetFuelCountToRefuel").Invoke(c,null));
 static readonly Dictionary<ThingDef,FuelRole> roles=new();
 static readonly Dictionary<CompRefuelable,(int tick,string why)> cache=new();
 const int CacheTicks=120;
 public const string Reason="топливо в резерве для кухни, медицины и климата";
 static FuelReserve(){
  try{
   var h=new Harmony("mmortall.hsk.localfixes.fuelreserve");
   var post=new HarmonyMethod(typeof(FuelReserve),nameof(Postfix));
   h.Patch(AccessTools.Method(typeof(RefuelWorkGiverUtility),nameof(RefuelWorkGiverUtility.CanRefuel)),postfix:post);
   var sk=AccessTools.Method("SK.FueledBuildingUtility:CanRefuel");
   if(sk!=null)h.Patch(sk,postfix:new HarmonyMethod(typeof(FuelReserve),nameof(PostfixSk)));
  }catch(Exception e){ Log.Error("[HSK-FuelPriority] fuel reserve patch failed: "+e); }
 }
 static void Postfix(ref bool __result,Thing t,bool forced){
  if(!__result||forced||(SkComp!=null&&t is ThingWithComps tw&&tw.AllComps.Any(c=>SkComp.IsInstanceOfType(c))))return;
  Apply(ref __result,t);
 }
 static void PostfixSk(ref bool __result,Thing t,bool forced){ if(__result&&!forced)Apply(ref __result,t); }
 static void Apply(ref bool result,Thing t){
  var why=BlockReason(t);
  if(why!=null){ JobFailReason.Is(why); result=false; }
 }
 public static FuelRole RoleOf(ThingDef def){
  if(roles.TryGetValue(def,out var r))return r;
  var recipes=def.AllRecipes;
  if(recipes!=null&&recipes.Count>0)
   r=recipes.Any(rc=>rc.products!=null&&rc.products.Any(p=>p.thingDef!=null&&(p.thingDef.IsNutritionGivingIngestible&&!p.thingDef.IsDrug||p.thingDef.IsMedicine)))?FuelRole.Priority:FuelRole.Craft;
  else if(def.comps.Any(c=>c.compClass!=null&&(typeof(CompHeatPusher).IsAssignableFrom(c.compClass)||typeof(CompTempControl).IsAssignableFrom(c.compClass)||c.compClass.Name=="CompHeatPusherAdvanced")))
   r=FuelRole.Priority;
  else r=FuelRole.Other;
  return roles[def]=r;
 }
 static bool IsSk(CompRefuelable c)=>SkComp!=null&&SkComp.IsInstanceOfType(c);
 // Fuel kinds this building would take right now.
 public static HashSet<ThingDef> FuelDefs(CompRefuelable c){
  if(IsSk(c)){
   if(c.HasFuel&&SkCurrent(c) is ThingDef cur)return new HashSet<ThingDef>{cur};
   return new HashSet<ThingDef>(SkFilter(c)?.AllowedThingDefs??c.Props.fuelFilter.AllowedThingDefs);
  }
  return new HashSet<ThingDef>(c.Props.fuelFilter.AllowedThingDefs);
 }
 // Items one refill takes. SK burns one item per fuel unit; vanilla scales by the fuel multiplier.
 static float Items(CompRefuelable c,float units)=>IsSk(c)?units:units/Math.Max(0.0001f,c.Props.FuelMultiplierCurrentDifficulty);
 public static int Need(CompRefuelable c)=>IsSk(c)?SkNeed(c):c.GetFuelCountToFullyRefuel();
 public static int Stock(Map map,IEnumerable<ThingDef> defs){
  int n=0;
  foreach(var d in defs)
   foreach(var t in map.listerThings.ThingsOfDef(d))
    if(t.Spawned&&!t.IsForbidden(Faction.OfPlayer)&&!t.Position.Fogged(map))n+=t.stackCount;
  return n;
 }
 // Fuel of these kinds the priority buildings would want if they all had to refill once.
 public static int Reserve(Map map,HashSet<ThingDef> defs){
  float total=0f;
  foreach(var b in map.listerBuildings.allBuildingsColonist){
   var c=b.GetComp<CompRefuelable>();
   if(c==null||!c.allowAutoRefuel||RoleOf(b.def)!=FuelRole.Priority)continue;
   var own=FuelDefs(c);
   if(!own.Overlaps(defs))continue;
   float want=Items(c,c.TargetFuelLevel);
   want-=Stock(map,own.Where(d=>!defs.Contains(d)));   // part another fuel kind already covers
   if(want>0f)total+=want;
  }
  return (int)Math.Ceiling(total);
 }
 public static void ResetCache()=>cache.Clear();
 public static string BlockReason(Thing t){
  if(t?.Map==null||RoleOf(t.def)!=FuelRole.Craft)return null;
  var c=t.TryGetComp<CompRefuelable>();
  if(c==null)return null;
  int now=Find.TickManager.TicksGame;
  if(cache.TryGetValue(c,out var hit)&&now-hit.tick<CacheTicks)return hit.why;
  var defs=FuelDefs(c);
  int reserve=Reserve(t.Map,defs);
  string why=null;
  if(reserve>0){
   int stock=Stock(t.Map,defs);
   if(stock-Need(c)<reserve)why=$"{Reason}: на складе {stock}, а нужно {reserve} в резерв и {Need(c)} на эту заправку";
  }
  if(cache.Count>512)cache.Clear();
  cache[c]=(now,why);
  return why;
 }
}
