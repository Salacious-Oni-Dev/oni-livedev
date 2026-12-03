using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using OniFramework.Studio;
using UnityEngine;
using UnityEngine.UI;

namespace OniLiveDev
{
    // Called only by KanimClones.RegisterLive, on the Unity thread.
    internal static class BuildMenuLive
    {
        static readonly HashSet<string> seen = new HashSet<string>();
        static readonly BindingFlags Fields = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

        internal static void Install()
        {
            KanimClones.RefreshMenus = (c, def) =>
            {
                string error = seen.Contains(def.PrefabID) ? Refresh(def) : Add(def, c.CategoryHash, c.Subcategory);
                if (error == null) seen.Add(def.PrefabID);
                else LiveLog.Write("LIVEDEV build menus: " + error);
            };
        }

        static FieldInfo Field(object target, string name)
        {
            for (Type t = target.GetType(); t != null; t = t.BaseType)
            {
                var f = t.GetField(name, Fields | BindingFlags.DeclaredOnly);
                if (f != null) return f;
            }
            throw new MissingFieldException(target.GetType().Name, name);
        }
        static T Get<T>(object target, string name) => (T)Field(target, name).GetValue(target);
        static void Set(object target, string name, object value) => Field(target, name).SetValue(target, value);
        static void Call(object target, string name, params object[] args) =>
            target.GetType().GetMethod(name, Fields).Invoke(target, args);

        static IEnumerable<BuildMenu.DisplayInfo> Leaves(BuildMenu.DisplayInfo node)
        {
            if (node.data is IList<BuildMenu.BuildingInfo>) yield return node;
            else if (node.data is IList<BuildMenu.DisplayInfo> children)
                foreach (var child in children)
                    foreach (var leaf in Leaves(child)) yield return leaf;
        }

        internal static string Add(BuildingDef def, HashedString category, string subcategory)
        {
            if (def == null) return "Missing building definition";
            try
            {
                // ONI static cache: BuildMenu OrderedBuildings. PLANORDER is already
                // published by Library (PlanScreen); never append a second plan entry.
                var roots = (IList<BuildMenu.DisplayInfo>)BuildMenu.OrderedBuildings.data;
                var root = roots.FirstOrDefault(n => n.category == category);
                var leaves = Leaves(BuildMenu.OrderedBuildings).ToList();
                var plan = TUNING.BUILDINGS.PLANORDER.FirstOrDefault(p => p.category == category);
                if (plan.buildingAndSubcategoryData == null) return "Unknown plan category: " + category;
                var members = new HashSet<string>(plan.buildingAndSubcategoryData.Select(b => b.Key));
                var subMembers = new HashSet<string>(plan.buildingAndSubcategoryData.Where(b => b.Value == subcategory).Select(b => b.Key));
                var leaf = leaves.FirstOrDefault(n => n.category == new HashedString(subcategory ?? ""));
                if (leaf.data == null) leaf = leaves.FirstOrDefault(n => n.category == category);
                if (leaf.data == null) leaf = leaves.OrderByDescending(n =>
                    ((IList<BuildMenu.BuildingInfo>)n.data).Count(b => subMembers.Contains(b.id)) * 10000 +
                    ((IList<BuildMenu.BuildingInfo>)n.data).Count(b => members.Contains(b.id))).FirstOrDefault();
                if (root.data != null && !Leaves(root).Any(n => n.category == leaf.category))
                    leaf = Leaves(root).First();
                if (leaf.data == null) return "No hotkey build category for " + category;
                // Reuse an existing hotkey subcategory: arbitrary plan subcategories have no
                // localized hotkey-menu title/action. The plan menu still uses the supplied one.
                if (!Leaves(BuildMenu.OrderedBuildings).Any(n => ((IList<BuildMenu.BuildingInfo>)n.data).Any(b => b.id == def.PrefabID)))
                    ((IList<BuildMenu.BuildingInfo>)leaf.data).Add(new BuildMenu.BuildingInfo(def.PrefabID, global::Action.NumActions));
                UpdatePlan(def, category);
                UpdateHotkey(def);
                return null;
            }
            catch (Exception e) { return def.PrefabID + ": " + e.GetBaseException().Message; }
        }

        internal static string Refresh(BuildingDef def)
        {
            if (def == null) return "Missing building definition";
            try
            {
                var plan = TUNING.BUILDINGS.PLANORDER.FirstOrDefault(p => p.buildingAndSubcategoryData.Any(b => b.Key == def.PrefabID));
                UpdatePlan(def, plan.category);
                UpdateHotkey(def);
                return null;
            }
            catch (Exception e) { return def.PrefabID + ": " + e.GetBaseException().Message; }
        }

        static void PreserveScroll(Component screen, System.Action update)
        {
            var scrolls = screen.GetComponentsInChildren<ScrollRect>(true);
            var positions = scrolls.Select(s => s.normalizedPosition).ToArray();
            try { update(); Canvas.ForceUpdateCanvases(); }
            finally { for (int i = 0; i < scrolls.Length; i++) if (scrolls[i] != null) scrolls[i].normalizedPosition = positions[i]; }
        }

        static void UpdatePlan(BuildingDef def, HashedString category)
        {
            // ONI static singleton: PlanScreen Instance. All caches below are instance
            // caches: :366 toggleEntries, :379/:381 category/order, :313-317 search.
            var screen = PlanScreen.Instance;
            if (screen == null) return; // Boot: OnSpawn builds the menus from the shared tables.
            PreserveScroll(screen, () =>
            {
                // PlanScreen caches are normally seeded only in OnSpawn.
                var states = Get<Dictionary<string, PlanScreen.RequirementsState>>(screen, "_buildableStatesByID");
                if (!states.ContainsKey(def.PrefabID)) states.Add(def.PrefabID, PlanScreen.RequirementsState.Materials);
                Get<Dictionary<Def, bool>>(screen, "_researchedDefs").Remove(def);
                var entries = Get<IList>(screen, "toggleEntries");
                var entry = entries.Cast<object>().FirstOrDefault(e => Get<HashedString>(e, "planCategory") == category);
                if (entry == null) throw new InvalidOperationException("Plan category is not initialized: " + category);
                var defs = Get<List<BuildingDef>>(entry, "buildingDefs");
                if (!defs.Contains(def) && Game.IsCorrectDlcActiveForCurrentSave(def))
                {
                    defs.Add(def);
                    var tech = Db.Get().TechItems.TryGet(def.PrefabID);
                    var required = Get<List<TechItem>>(entry, "requiredTechItems");
                    if (tech == null) required.Clear();
                    else if (defs.All(d => Db.Get().TechItems.TryGet(d.PrefabID) != null) && !required.Contains(tech)) required.Add(tech);
                    Call(entry, "Refresh");
                }
                var categories = Get<Dictionary<Tag, HashedString>>(screen, "tagCategoryMap");
                var order = Get<Dictionary<Tag, int>>(screen, "tagOrderMap");
                int index = 0;
                foreach (var p in TUNING.BUILDINGS.PLANORDER)
                    foreach (var b in p.buildingAndSubcategoryData) { categories[new Tag(b.Key)] = p.category; order[new Tag(b.Key)] = index++; }
                // Recreate search objects together: subcategories hold references to building caches.
                foreach (string cache in new[] { "buildingDefSearchCaches", "subcategorySearchCaches", "subcategorySearchCachesByBuildingPrefab" })
                    Get<IDictionary>(screen, cache).Clear();
                Set(screen, "lastBoundSearchString", null);
                // PlanScreen cache subgroup objects/order after the first spawn.
                var groups = Get<Dictionary<string, GameObject>>(screen, "allSubCategoryObjects");
                var stable = Get<List<string>>(screen, "stableSubcategoryOrder");
                foreach (var p in TUNING.BUILDINGS.PLANORDER)
                    foreach (var b in p.buildingAndSubcategoryData)
                        if (!groups.ContainsKey(b.Value))
                        {
                            var group = Util.KInstantiateUI(Get<GameObject>(screen, "subgroupPrefab"), screen.GroupsTransform.gameObject, true);
                            groups[b.Value] = group;
                            stable.Add(b.Value);
                            group.SetActive(false);
                        }
                Call(screen, "RefreshBuildableStates", true);
                screen.Refresh(); // PlanScreen reuses buttons, selection and search text.
                Call(screen, "ForceUpdateAllCategoryToggles", new object[] { null });
            });
        }

        static void UpdateHotkey(BuildingDef def)
        {
            // ONI static singleton: BuildMenu Instance; OrderedBuildings is above.
            // Instance maps: BuildMenu. Do not call Initialize: it destroys submenus.
            var menu = BuildMenu.Instance;
            if (menu == null) return;
            PreserveScroll(menu, () =>
            {
                var maps = Get<Dictionary<HashedString, List<BuildingDef>>>(menu, "categorizedBuildingMap");
                var categories = Get<Dictionary<Tag, HashedString>>(menu, "tagCategoryMap");
                var order = Get<Dictionary<Tag, int>>(menu, "tagOrderMap");
                var submenus = Get<Dictionary<HashedString, BuildMenuCategoriesScreen>>(menu, "submenus");
                int index = 0;
                foreach (var leaf in Leaves(BuildMenu.OrderedBuildings))
                {
                    var infos = (IList<BuildMenu.BuildingInfo>)leaf.data;
                    foreach (var info in infos) { categories[new Tag(info.id)] = leaf.category; order[new Tag(info.id)] = index++; }
                    if (!infos.Any(b => b.id == def.PrefabID)) continue;
                    if (!maps.TryGetValue(leaf.category, out var list)) maps[leaf.category] = list = new List<BuildingDef>();
                    if (!list.Contains(def)) list.Add(def);
                    def.HotKey = infos.First(b => b.id == def.PrefabID).hotkey;
                    // Leaf screens reference the same infos list; category screens/maps stay intact.
                    var buildings = Get<BuildMenuBuildingsScreen>(menu, "buildingsScreen");
                    if (buildings != null && buildings.gameObject.activeSelf && submenus.TryGetValue(leaf.category, out var submenu) && submenu.gameObject.activeSelf)
                    {
                        var selected = Get<BuildingDef>(buildings, "selectedBuilding");
                        bool focus = buildings.HasFocus;
                        buildings.Configure(leaf.category, infos);
                        Set(buildings, "selectedBuilding", selected);
                        buildings.SetHasFocus(focus);
                        buildings.UpdateBuildableStates();
                    }
                }
                menu.Refresh();
            });
        }
    }
}
