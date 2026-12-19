using System;
using System.Collections.Generic;
using MartinGC94.DisplayConfig.API;
using MartinGC94.DisplayConfig.Native.Structs;
using MartinGC94.DisplayConfig.Native.Enums;

// Result of a topology request. A monitor that Windows currently exposes but
// that cannot be routed is reported as skipped instead of failing the whole
// request, so a stale "2+3" record never turns into a parameter error.
public class TopologyPlan {
    public DisplayConfig Config;
    public List<string> SkippedDevices = new List<string>();
}

public static class StrictTopology {
    public static string Key(DISPLAYCONFIG_PATH_INFO p) {
        return p.targetInfo.adapterId.HighPart + ":" + p.targetInfo.adapterId.LowPart + ":" + p.targetInfo.id;
    }
    public static string SourceKey(DISPLAYCONFIG_PATH_INFO p) {
        return p.sourceInfo.adapterId.HighPart + ":" + p.sourceInfo.adapterId.LowPart + ":" + p.sourceInfo.id;
    }
    public static bool IsActivePath(DISPLAYCONFIG_PATH_INFO p) { return ((uint)p.flags & 1) != 0; }

    private static bool IsActive(DisplayConfig config,string device) {
        if (config.AvailablePathNames == null || config.PathArray == null) return false;
        for(int n=0;n<config.AvailablePathNames.Length;n++) {
            if(!String.Equals(config.AvailablePathNames[n].monitorDevicePath,device,StringComparison.OrdinalIgnoreCase)) continue;
            var target=config.PathArray[config.AvailablePathIndexes[n]];
            foreach(var path in config.PathArray) if(Key(path)==Key(target) && IsActivePath(path)) return true;
        }
        return false;
    }

    // Saved snapshots supply the mode intent only. Routing, adapter LUIDs and
    // source/target identity always come from the live topology.
    private static bool FindIntent(DisplayConfig[] snapshots,string device,out DISPLAYCONFIG_PATH_INFO intent,out DisplayConfig owner) {
        intent = new DISPLAYCONFIG_PATH_INFO();
        owner = null;
        foreach (var snapshot in snapshots) {
            if (snapshot == null || snapshot.AvailablePathNames == null || snapshot.PathArray == null || snapshot.ModeArray == null) continue;
            for(int n=0;n<snapshot.AvailablePathNames.Length;n++) {
                if(!String.Equals(snapshot.AvailablePathNames[n].monitorDevicePath,device,StringComparison.OrdinalIgnoreCase)) continue;
                var candidate=snapshot.PathArray[snapshot.AvailablePathIndexes[n]];
                foreach(var active in snapshot.PathArray) {
                    if(Key(active)!=Key(candidate) || !IsActivePath(active)) continue;
                    if(active.sourceInfo.modeInfoIdx>=snapshot.ModeArray.Length || active.targetInfo.modeInfoIdx>=snapshot.ModeArray.Length) break;
                    intent=active; owner=snapshot; return true;
                }
            }
        }
        return false;
    }

    public static TopologyPlan Plan(DisplayConfig[] snapshots, string[] devicePaths) {
        if (snapshots.Length == 0) throw new InvalidOperationException("缺少当前显示路径。");
        return PlanWithIntent(snapshots[0], snapshots, devicePaths);
    }

    // 恢复旧组合时优先使用旧几何参数，当前快照只提供实时路由。
    public static TopologyPlan PlanWithIntent(DisplayConfig live, DisplayConfig[] snapshots, string[] devicePaths) {
        if (live.AvailablePathNames == null || live.PathArray == null || live.ModeArray == null)
            throw new InvalidOperationException("缺少当前显示路径。");
        var paths = new List<DISPLAYCONFIG_PATH_INFO>();
        var modes = new List<DISPLAYCONFIG_MODE_INFO>();
        var sources = new HashSet<string>();
        var plan = new TopologyPlan();
        var ordered = new List<string>(devicePaths);
        // Reserve sources already used by active outputs before inactive ones.
        ordered.Sort(delegate(string a, string b) { return IsActive(live,b).CompareTo(IsActive(live,a)); });
        foreach (string device in ordered) {
            DISPLAYCONFIG_PATH_INFO route = new DISPLAYCONFIG_PATH_INFO();
            bool found=false;
            for(int n=0;n<live.AvailablePathNames.Length;n++) {
                if(!String.Equals(live.AvailablePathNames[n].monitorDevicePath,device,StringComparison.OrdinalIgnoreCase)) continue;
                var target=live.PathArray[live.AvailablePathIndexes[n]];
                foreach(var candidate in live.PathArray) {
                    if(Key(candidate)!=Key(target) || !candidate.targetInfo.targetAvailable) continue;
                    string source=SourceKey(candidate);
                    if(sources.Contains(source)) continue;
                    if(!found || IsActivePath(candidate)) {route=candidate;found=true;}
                    if(IsActivePath(candidate)) break;
                }
            }
            // The monitor is not exposed by the current driver state at all.
            // Skip it and let the caller report a degraded result.
            if(!found) { plan.SkippedDevices.Add(device); continue; }
            DISPLAYCONFIG_PATH_INFO path;
            DISPLAYCONFIG_MODE_INFO sm;
            DISPLAYCONFIG_MODE_INFO tm;
            DISPLAYCONFIG_PATH_INFO intent;
            DisplayConfig intentOwner;
            if(FindIntent(snapshots,device,out intent,out intentOwner)) {
                path=intent;
                sm=intentOwner.ModeArray[intent.sourceInfo.modeInfoIdx];
                tm=intentOwner.ModeArray[intent.targetInfo.modeInfoIdx];
            } else {
                // Connected but currently disabled in Windows and no cached
                // intent exists. Reuse the monitor's own current mode so the
                // switch can still be attempted instead of failing outright.
                if(route.sourceInfo.modeInfoIdx>=live.ModeArray.Length || route.targetInfo.modeInfoIdx>=live.ModeArray.Length) {
                    plan.SkippedDevices.Add(device); continue;
                }
                path=route;
                sm=live.ModeArray[route.sourceInfo.modeInfoIdx];
                tm=live.ModeArray[route.targetInfo.modeInfoIdx];
            }
            // Keep saved geometry/timing intent, but use only current routing.
            path.sourceInfo=route.sourceInfo;
            var savedTarget=path.targetInfo;
            path.targetInfo=route.targetInfo;
            path.targetInfo.rotation=savedTarget.rotation;
            path.targetInfo.scaling=savedTarget.scaling;
            path.targetInfo.refreshRate=savedTarget.refreshRate;
            path.targetInfo.scanlineOrdering=savedTarget.scanlineOrdering;
            path.flags=route.flags | (PathInfoFlags)1;
            sm.adapterId=route.sourceInfo.adapterId;sm.id=route.sourceInfo.id;
            tm.adapterId=route.targetInfo.adapterId;tm.id=route.targetInfo.id;
            path.sourceInfo.modeInfoIdx=(uint)modes.Count; modes.Add(sm);
            path.targetInfo.modeInfoIdx=(uint)modes.Count; modes.Add(tm);
            sources.Add(SourceKey(route));
            paths.Add(path);
        }
        if (paths.Count==0) throw new InvalidOperationException("至少保留一块屏幕。");
        plan.Config = new DisplayConfig { PathArray=paths.ToArray(), ModeArray=modes.ToArray() };
        return plan;
    }
    public static void Validate(DisplayConfig c) { c.ApplyConfig((SetDisplayConfigFlags)(32|64)); }
    public static void Apply(DisplayConfig c) { c.ApplyConfig((SetDisplayConfigFlags)(32|128)); }
    // SDC_SAVE_TO_DATABASE is deliberately absent from temporary Apply.
    public static void Persist(DisplayConfig c) { c.ApplyConfig((SetDisplayConfigFlags)(32|128|512)); }
}