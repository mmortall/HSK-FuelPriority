using System;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using RimWorld;
using Verse;
using Verse.AI;
namespace HSKFuelPriority;
// Fuel goes to kitchen, medicine and climate first, craft last.
// A craft bench (work table with no meal or medicine recipe; drug recipes do not count) is not auto-refueled when the fuel it
// may take, less one refill of every priority building that burns the same kinds, cannot fill it. The reserve is per fuel kind:
// a kind no priority building accepts (peat for a kiln) is never held back, and a craft bench takes such kinds first.
// An empty bench with bills to do is always refueled, so the reserve never makes crafting impossible.
// Priority: work tables that cook food or make medicine (stoves, campfires, grills) and non-workbench buildings
// that heat or cool (heaters, fireplaces, coolers). Everything else (generators, lamps) is not touched.
// A forced (right-click) refuel is never blocked. The player can override the role per building (FuelPriority.cs).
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
 static FuelReserve(){
  try{
   var h=new Harmony("mmortall.hsk.localfixes.fuelreserve");
   var post=new HarmonyMethod(typeof(FuelReserve),nameof(Postfix));
   h.Patch(AccessTools.Method(typeof(RefuelWorkGiverUtility),nameof(RefuelWorkGiverUtility.CanRefuel)),postfix:post);
   var sk=AccessTools.Method("SK.FueledBuildingUtility:CanRefuel");
   if(sk!=null)h.Patch(sk,postfix:new HarmonyMethod(typeof(FuelReserve),nameof(PostfixSk)));
   var best=AccessTools.Method(typeof(RefuelWorkGiverUtility),"FindBestFuel");
   if(best!=null)h.Patch(best,postfix:new HarmonyMethod(typeof(FuelReserve),nameof(BestFuel)));
   var skBest=AccessTools.Method("SK.FueledBuildingUtility:FindBestFuel");
   if(skBest!=null)h.Patch(skBest,postfix:new HarmonyMethod(typeof(FuelReserve),nameof(BestFuelSk)));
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
 // A craft bench burns fuel no priority building wants before fuel it shares with them.
 static void BestFuel(Pawn pawn,Thing refuelable,ref Thing __result)=>Prefer(pawn,refuelable,999f,ref __result);
 static void BestFuelSk(Pawn pawn,object fueled,ref Thing __result){
  if(fueled is ThingComp tc)Prefer(pawn,tc.parent,AccessTools.Field(SkComp,"ingredientSearchRadius")?.GetValue(fueled) is float r?r:999f,ref __result);
 }
 static void Prefer(Pawn pawn,Thing b,float radius,ref Thing result){
  if(result==null||b?.Map==null||FuelPriority.Role(b)!=FuelRole.Craft)return;
  var c=b.TryGetComp<CompRefuelable>(); if(c==null)return;
  var shared=PriorityFuels(b.Map);
  if(!shared.Contains(result.def))return;
  var own=FuelDefs(c).Where(d=>!shared.Contains(d)).ToList();
  if(own.Count==0)return;
  var root=b.def.hasInteractionCell?b.InteractionCell:b.Position;
  var alt=GenClosest.ClosestThingReachable(root,b.Map,ThingRequest.ForGroup(ThingRequestGroup.HaulableEver),PathEndMode.ClosestTouch,TraverseParms.For(pawn),radius,
   x=>own.Contains(x.def)&&x.stackCount>0&&!x.IsForbidden(pawn)&&pawn.CanReserve(x));
  if(alt!=null)result=alt;
 }
 // Fuel kinds some auto-refueled priority building on this map can take right now.
 public static HashSet<ThingDef> PriorityFuels(Map map){
  var set=new HashSet<ThingDef>();
  foreach(var b in map.listerBuildings.allBuildingsColonist){
   var c=b.GetComp<CompRefuelable>();
   if(c!=null&&c.allowAutoRefuel&&FuelPriority.Role(b)==FuelRole.Priority)set.UnionWith(FuelDefs(c));
  }
  return set;
 }
 // Auto role from the def. Cooking or medicine benches, heaters and coolers, hot-water boilers and medical bed facilities hold the reserve;
 // other benches wait for it; generators, lamps and machines that only warm a little are left alone.
 public static FuelRole RoleOf(ThingDef def){
  if(roles.TryGetValue(def,out var r))return r;
  var recipes=def.AllRecipes;
  var comps=def.comps.Where(c=>c.compClass!=null).ToList();
  bool Has<T>()=>comps.Any(c=>typeof(T).IsAssignableFrom(c.compClass));
  if(recipes!=null&&recipes.Count>0)
   r=recipes.Any(rc=>rc.products!=null&&rc.products.Any(p=>p.thingDef!=null&&(p.thingDef.IsNutritionGivingIngestible&&!p.thingDef.IsDrug||p.thingDef.IsMedicine)))?FuelRole.Priority:FuelRole.Craft;
  else if(Has<CompPowerPlant>()||comps.Any(c=>c.compClass.Name.StartsWith("CompPowerPlant")))r=FuelRole.Other;
  else if(Has<CompTempControl>()||comps.Any(c=>c.compClass.Name=="CompBoiler")||MedicalFacility(def))r=FuelRole.Priority;
  else r=Math.Abs(HeatOf(comps))>=(Has<CompPowerTrader>()?HeaterMachine:Heater)?FuelRole.Priority:FuelRole.Other;
  return roles[def]=r;
 }
 // Heat per second at or above which a building counts as a heater or cooler: torches and candles give ~3.5, a campfire 21.
 public const float Heater=9f, HeaterMachine=50f;
 // Largest heatPerSecond of any heat comp, vanilla or modded (SK's CompHeatPusherAdvanced keeps it in its own props class).
 public static float Heat(ThingDef def)=>HeatOf(def.comps);
 static float HeatOf(IEnumerable<CompProperties> comps)=>comps.Select(c=>AccessTools.Field(c.GetType(),"heatPerSecond")?.GetValue(c) is float f?f:0f).DefaultIfEmpty(0f).OrderByDescending(h=>Math.Abs(h)).First();
 static bool MedicalFacility(ThingDef def)=>def.HasComp(typeof(CompFacility))&&DefDatabase<ThingDef>.AllDefs.Any(b=>b.IsBed&&b.GetCompProperties<CompProperties_AffectedByFacilities>()?.linkableFacilities?.Contains(def)==true);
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
   if(c==null||!c.allowAutoRefuel||FuelPriority.Role(b)!=FuelRole.Priority)continue;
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
  if(t?.Map==null||FuelPriority.Role(t)!=FuelRole.Craft)return null;
  var c=t.TryGetComp<CompRefuelable>();
  if(c==null)return null;
  int now=Find.TickManager.TicksGame;
  if(cache.TryGetValue(c,out var hit)&&now-hit.tick<CacheTicks)return hit.why;
  string why=null;
  if(!(c.HasFuel==false&&t is Building_WorkTable wt&&wt.billStack.AnyShouldDoNow)){
   var defs=FuelDefs(c);
   var shared=new HashSet<ThingDef>(defs.Where(PriorityFuels(t.Map).Contains));
   int reserve=shared.Count>0?Reserve(t.Map,shared):0;
   if(reserve>0){
    int sharedStock=Stock(t.Map,shared), stock=Stock(t.Map,defs), need=Need(c);
    int free=stock-sharedStock+Math.Max(0,sharedStock-reserve);
    if(free<need)why="HSKFP_Reason".Translate(stock,reserve,need);
   }
  }
  if(cache.Count>512)cache.Clear();
  cache[c]=(now,why);
  return why;
 }
}
