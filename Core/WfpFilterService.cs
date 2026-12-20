using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;
using Microsoft.UI.Xaml.Media;

namespace WinNetControl.Core;

public sealed class WfpFilterConditionItem
{
    public string FieldKey  { get; set; } = "";
    public string MatchType { get; set; } = "";
    public string ValueType { get; set; } = "";
    public string ValueText { get; set; } = "";
    public string RawXml    { get; set; } = "";
}

public sealed class WfpFilterItem
{
    public string FilterKey       { get; set; } = "";
    public string FilterId        { get; set; } = "";
    public string Name            { get; set; } = "";
    public string Description     { get; set; } = "";
    public string LayerKey        { get; set; } = "";
    public string LayerName       { get; set; } = "";
    public string SubLayerKey     { get; set; } = "";
    public string SubLayerName    { get; set; } = "";
    public string ProviderKey     { get; set; } = "";
    public string ProviderName    { get; set; } = "";
    public string ActionType      { get; set; } = "";
    public string CalloutKey      { get; set; } = "";
    public string WeightType      { get; set; } = "";
    public string WeightValue     { get; set; } = "";
    public string EffectiveWeight { get; set; } = "";
    public List<string> Flags     { get; set; } = new();
    public List<WfpFilterConditionItem> Conditions { get; set; } = new();
    public string RawXml          { get; set; } = "";
    public bool   IsEnabled       { get; set; } = true;
    public bool   CanAutoRestore  { get; set; } = true;
    public string RestoreNote     { get; set; } = "";
    public DateTime? DisabledAt   { get; set; }

    public string DisplayName => string.IsNullOrWhiteSpace(Name) ? FilterKey : Name;
    public string FlagsText   => Flags.Count == 0 ? "None" : string.Join(", ", Flags.Select(f => f.Replace("FWPM_FILTER_FLAG_", "")));
    public bool   IsPermanent => Flags.Any(f => f.Contains("PERMANENT", StringComparison.OrdinalIgnoreCase));
    public bool   IsBootTime  => Flags.Any(f => f.Contains("BOOTTIME", StringComparison.OrdinalIgnoreCase));
    public bool   IsPersistent => Flags.Any(f => f.Contains("PERSISTENT", StringComparison.OrdinalIgnoreCase));
    public bool   IsWncFilter => DisplayName.StartsWith("WinNetControl", StringComparison.OrdinalIgnoreCase);

    public string ActionLabel => ActionType switch
    {
        var a when a.Contains("BLOCK", StringComparison.OrdinalIgnoreCase)   => "BLOCK",
        var a when a.Contains("PERMIT", StringComparison.OrdinalIgnoreCase)  => "PERMIT",
        var a when a.Contains("CALLOUT", StringComparison.OrdinalIgnoreCase) => "CALLOUT",
        _ => string.IsNullOrEmpty(ActionType) ? "OTHER" : ActionType.Replace("FWP_ACTION_", "")
    };

    public SolidColorBrush ActionBrush => ActionLabel switch
    {
        "BLOCK"   => new SolidColorBrush(Microsoft.UI.Colors.IndianRed),
        "PERMIT"  => new SolidColorBrush(Microsoft.UI.Colors.SeaGreen),
        "CALLOUT" => new SolidColorBrush(Microsoft.UI.Colors.SteelBlue),
        _         => new SolidColorBrush(Microsoft.UI.Colors.Gray),
    };

    public string StateLabel => IsEnabled ? (IsPermanent ? "Active*" : "Active") : "Disabled";

    public SolidColorBrush StateBrush => IsEnabled
        ? (IsPermanent
            ? new SolidColorBrush(Microsoft.UI.Colors.Goldenrod)
            : new SolidColorBrush(Microsoft.UI.Colors.LimeGreen))
        : new SolidColorBrush(Microsoft.UI.Colors.Tomato);

    public string ToggleGlyph => IsEnabled ? "\uE769" : "\uE768"; // Pause / Play

    public string ConditionSummary
    {
        get
        {
            if (Conditions.Count == 0) return Description;
            var first = Conditions[0];
            string fld = WfpFilterService.FriendlyFieldName(first.FieldKey);
            string summary = $"{fld} {first.MatchType.Replace("FWP_MATCH_", "")} {first.ValueText}";
            return Conditions.Count > 1 ? $"{summary}  (+{Conditions.Count - 1} more)" : summary;
        }
    }

    public string ProviderDisplay => string.IsNullOrWhiteSpace(ProviderName)
        ? (string.IsNullOrWhiteSpace(ProviderKey) ? "Built-in / Unknown" : ProviderKey)
        : ProviderName;

    public string LayerDisplay => string.IsNullOrWhiteSpace(LayerName) ? LayerKey : LayerName;

    public string WeightDisplay => string.IsNullOrEmpty(EffectiveWeight)
        ? (string.IsNullOrEmpty(WeightValue) ? WeightType : WeightValue)
        : EffectiveWeight;
}

/// <summary>
/// Manages Windows Filtering Platform (WFP) filters using `netsh wfp show state`
/// for fast streaming enumeration and native `fwpuclnt.dll` P/Invoke for real
/// filter removal, creation, and snapshot-backed enable/disable control.
/// </summary>
public static class WfpFilterService
{
    private static readonly string StorePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "WinNetControl", "disabled_wfp_filters.json");

    // ── Known WFP Layer GUIDs ─────────────────────────────────────────────────
    public static readonly Guid FWPM_LAYER_ALE_AUTH_RECV_ACCEPT_V4 = new("e1cd9fe7-f4b5-4273-96c0-592e487b8650");
    public static readonly Guid FWPM_LAYER_ALE_AUTH_RECV_ACCEPT_V6 = new("a3b42c97-9f04-4672-b87e-cee9c483257f");
    public static readonly Guid FWPM_LAYER_ALE_AUTH_CONNECT_V4     = new("c38d57d1-05a7-4c33-904f-7fbceee60e82");
    public static readonly Guid FWPM_LAYER_ALE_AUTH_CONNECT_V6     = new("4a72393b-319f-44bc-84c3-ba54dcb3b6b4");
    public static readonly Guid FWPM_LAYER_OUTBOUND_IPPACKET_V4    = new("1e5c9fae-8a84-4135-a331-950b54229867");
    public static readonly Guid FWPM_LAYER_INBOUND_IPPACKET_V4     = new("c86fd1bf-21cd-497e-a0bb-17425c885c58");
    public static readonly Guid FWPM_LAYER_OUTBOUND_TRANSPORT_V4   = new("09e61aea-d214-46e2-9b21-b26b0b2f28c8");
    public static readonly Guid FWPM_LAYER_INBOUND_TRANSPORT_V4    = new("5926dfc8-e3cf-4426-a283-dc393f5d0f9d");

    // ── Known WFP Condition Field GUIDs ───────────────────────────────────────
    public static readonly Guid FWPM_CONDITION_IP_REMOTE_ADDRESS   = new("b235ae9a-1d64-49b8-a44c-5ff3d9095045");
    public static readonly Guid FWPM_CONDITION_IP_LOCAL_ADDRESS    = new("d9ee00de-c1ef-4617-bfe3-ffd8f5a08957");
    public static readonly Guid FWPM_CONDITION_IP_REMOTE_PORT      = new("c35a604d-d22b-4e1a-91b4-68f674ee674b");
    public static readonly Guid FWPM_CONDITION_IP_LOCAL_PORT       = new("0c1ba1af-5765-453f-af22-a8f791ac775b");
    public static readonly Guid FWPM_CONDITION_IP_PROTOCOL         = new("3971ef2b-623e-4f9a-8cb1-6e79b806b9a7");
    public static readonly Guid FWPM_CONDITION_ALE_APP_ID          = new("d78e1e87-8644-4ea5-9437-d809ecefc971");

    private static readonly Dictionary<string, string> KnownLayers = new(StringComparer.OrdinalIgnoreCase)
    {
        ["e1cd9fe7-f4b5-4273-96c0-592e487b8650"] = "ALE_AUTH_RECV_ACCEPT_V4",
        ["a3b42c97-9f04-4672-b87e-cee9c483257f"] = "ALE_AUTH_RECV_ACCEPT_V6",
        ["c38d57d1-05a7-4c33-904f-7fbceee60e82"] = "ALE_AUTH_CONNECT_V4",
        ["4a72393b-319f-44bc-84c3-ba54dcb3b6b4"] = "ALE_AUTH_CONNECT_V6",
        ["1e5c9fae-8a84-4135-a331-950b54229867"] = "OUTBOUND_IPPACKET_V4",
        ["c86fd1bf-21cd-497e-a0bb-17425c885c58"] = "INBOUND_IPPACKET_V4",
        ["09e61aea-d214-46e2-9b21-b26b0b2f28c8"] = "OUTBOUND_TRANSPORT_V4",
        ["5926dfc8-e3cf-4426-a283-dc393f5d0f9d"] = "INBOUND_TRANSPORT_V4",
        ["c4f8a4b2-0304-4e85-b107-4b65f441955e"] = "ALE_RESOURCE_ASSIGNMENT_V4",
        ["55a650e1-5f0a-4eca-a653-88f53b26aa8c"] = "ALE_AUTH_LISTEN_V4",
        ["7ac9de24-17dd-4814-b4bd-a9fbc95a321b"] = "ALE_FLOW_ESTABLISHED_V4",
        ["af80470a-5596-4c13-9992-539e6fe57967"] = "ALE_FLOW_ESTABLISHED_V6",
        ["c38d57d1-05a7-4c33-904f-7fbceee60e83"] = "ALE_CONNECT_REDIRECT_V4",
        ["c6e63c8c-b784-4562-aa7d-0a67cfcaf9a3"] = "ALE_CONNECT_REDIRECT_V6",
        ["b16b0a6e-2b2a-41a3-8b39-bd3ffc855ff8"] = "DATAGRAM_DATA_V4",
        ["260a7041-5c30-4703-9d36-7788840325a5"] = "STREAM_V4",
    };

    private static readonly Dictionary<string, string> KnownFields = new(StringComparer.OrdinalIgnoreCase)
    {
        ["b235ae9a-1d64-49b8-a44c-5ff3d9095045"] = "RemoteIP",
        ["d9ee00de-c1ef-4617-bfe3-ffd8f5a08957"] = "LocalIP",
        ["c35a604d-d22b-4e1a-91b4-68f674ee674b"] = "RemotePort",
        ["0c1ba1af-5765-453f-af22-a8f791ac775b"] = "LocalPort",
        ["3971ef2b-623e-4f9a-8cb1-6e79b806b9a7"] = "Protocol",
        ["d78e1e87-8644-4ea5-9437-d809ecefc971"] = "AppId",
    };

    public static string FriendlyFieldName(string raw)
    {
        if (string.IsNullOrEmpty(raw)) return "Field";
        if (raw.StartsWith("FWPM_CONDITION_", StringComparison.OrdinalIgnoreCase))
            return raw["FWPM_CONDITION_".Length..];
        string g = raw.Trim('{', '}');
        return KnownFields.TryGetValue(g, out var n) ? n : raw;
    }

    public static string FriendlyLayerName(string raw)
    {
        if (string.IsNullOrEmpty(raw)) return "Unknown";
        if (raw.StartsWith("FWPM_LAYER_", StringComparison.OrdinalIgnoreCase))
            return raw["FWPM_LAYER_".Length..];
        string g = raw.Trim('{', '}');
        return KnownLayers.TryGetValue(g, out var n) ? n : raw;
    }

    // ── Enumeration (streaming XML from `netsh wfp show state`) ───────────────
    public static (bool ok, List<WfpFilterItem> filters, string error) LoadAllFilters()
    {
        if (!FirewallService.IsAdministrator())
            return (false, new List<WfpFilterItem>(),
                "Administrator privileges are required to view and control WFP filters. Restart WinNetControl as Administrator.");

        string tempXml = Path.Combine(Path.GetTempPath(), $"wnc_wfp_{Guid.NewGuid():N}.xml");
        try
        {
            var (ok, output) = ElevatedRunner.RunDirect("netsh", $"wfp show state file=\"{tempXml}\"", 45_000);
            if (!File.Exists(tempXml) || new FileInfo(tempXml).Length == 0)
            {
                // Fallback to `show filters` if `show state` isn't supported or timed out
                (ok, output) = ElevatedRunner.RunDirect("netsh", $"wfp show filters file=\"{tempXml}\"", 45_000);
            }

            if (!File.Exists(tempXml) || new FileInfo(tempXml).Length == 0)
                return (false, new List<WfpFilterItem>(),
                    string.IsNullOrWhiteSpace(output) ? "netsh wfp returned no data." : output);

            var providers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var subLayers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var activeFilters = new List<WfpFilterItem>();

            var settings = new XmlReaderSettings
            {
                IgnoreWhitespace = true,
                IgnoreComments = true,
                DtdProcessing = DtdProcessing.Prohibit
            };

            // Pass 1: collect provider & sublayer names + filter nodes using streaming XmlReader
            // Note: XElement.ReadFrom advances reader to the node AFTER </item>, so only call
            // reader.Read() on branches that did not consume the current element.
            using (var fs = File.OpenRead(tempXml))
            using (var reader = XmlReader.Create(fs, settings))
            {
                string currentSection = "";
                bool moved = reader.Read();
                while (moved && !reader.EOF)
                {
                    if (reader.NodeType == XmlNodeType.Element)
                    {
                        if (reader.Name is "providers" or "subLayers" or "filters")
                        {
                            currentSection = reader.Name;
                            moved = reader.Read();
                            continue;
                        }
                        if (reader.Name == "item" && currentSection == "providers")
                        {
                            var el = XElement.ReadFrom(reader) as XElement;
                            string? key = el?.Element("providerKey")?.Value?.Trim();
                            string? name = el?.Element("displayData")?.Element("name")?.Value?.Trim();
                            if (!string.IsNullOrEmpty(key) && !string.IsNullOrEmpty(name))
                                providers[key.Trim('{', '}')] = name;
                            continue;
                        }
                        if (reader.Name == "item" && currentSection == "subLayers")
                        {
                            var el = XElement.ReadFrom(reader) as XElement;
                            string? key = el?.Element("subLayerKey")?.Value?.Trim();
                            string? name = el?.Element("displayData")?.Element("name")?.Value?.Trim();
                            if (!string.IsNullOrEmpty(key) && !string.IsNullOrEmpty(name))
                                subLayers[key.Trim('{', '}')] = name;
                            continue;
                        }
                        if (reader.Name == "item" && currentSection == "filters")
                        {
                            var el = XElement.ReadFrom(reader) as XElement;
                            if (el != null)
                            {
                                var item = ParseFilterElement(el);
                                if (!string.IsNullOrEmpty(item.FilterKey))
                                    activeFilters.Add(item);
                            }
                            continue;
                        }
                    }
                    else if (reader.NodeType == XmlNodeType.EndElement &&
                             reader.Name is "providers" or "subLayers" or "filters")
                    {
                        currentSection = "";
                    }
                    moved = reader.Read();
                }
            }

            // Enrich friendly provider / sublayer names
            foreach (var f in activeFilters)
            {
                string pk = f.ProviderKey.Trim('{', '}');
                if (providers.TryGetValue(pk, out var pn)) f.ProviderName = pn;
                string sk = f.SubLayerKey.Trim('{', '}');
                if (subLayers.TryGetValue(sk, out var sn)) f.SubLayerName = sn;
                f.LayerName = FriendlyLayerName(f.LayerKey);
            }

            // Merge locally disabled (backed-up) filters so users can re-enable them right in the list!
            var disabled = LoadDisabledStore();
            var activeKeys = activeFilters.Select(f => NormalizeGuid(f.FilterKey)).ToHashSet(StringComparer.OrdinalIgnoreCase);

            foreach (var d in disabled)
            {
                if (!activeKeys.Contains(NormalizeGuid(d.FilterKey)))
                {
                    d.IsEnabled = false;
                    activeFilters.Add(d);
                }
            }

            return (true, activeFilters, "");
        }
        catch (Exception ex)
        {
            return (false, new List<WfpFilterItem>(), ex.Message);
        }
        finally
        {
            try { if (File.Exists(tempXml)) File.Delete(tempXml); } catch { }
        }
    }

    private static WfpFilterItem ParseFilterElement(XElement el)
    {
        var item = new WfpFilterItem
        {
            FilterKey       = el.Element("filterKey")?.Value?.Trim() ?? "",
            FilterId        = el.Element("filterId")?.Value?.Trim() ?? "",
            Name            = el.Element("displayData")?.Element("name")?.Value?.Trim() ?? "",
            Description     = el.Element("displayData")?.Element("description")?.Value?.Trim() ?? "",
            LayerKey        = el.Element("layerKey")?.Value?.Trim() ?? "",
            SubLayerKey     = el.Element("subLayerKey")?.Value?.Trim() ?? "",
            ProviderKey     = el.Element("providerKey")?.Value?.Trim() ?? "",
            ActionType      = el.Element("action")?.Element("type")?.Value?.Trim() ?? "",
            CalloutKey      = el.Element("action")?.Element("calloutKey")?.Value?.Trim() ?? "",
            WeightType      = el.Element("weight")?.Element("type")?.Value?.Trim() ?? "",
            EffectiveWeight = ExtractWeightText(el.Element("effectiveWeight")),
            WeightValue     = ExtractWeightText(el.Element("weight")),
            RawXml          = el.ToString(SaveOptions.None),
            IsEnabled       = true
        };
        item.LayerName = FriendlyLayerName(item.LayerKey);

        var flagsEl = el.Element("flags");
        if (flagsEl != null)
        {
            foreach (var fe in flagsEl.Elements("item"))
            {
                string fv = fe.Value.Trim();
                if (!string.IsNullOrEmpty(fv)) item.Flags.Add(fv);
            }
            if (!flagsEl.HasElements && !string.IsNullOrWhiteSpace(flagsEl.Value))
                item.Flags.Add(flagsEl.Value.Trim());
        }

        var condsEl = el.Element("filterCondition");
        if (condsEl != null)
        {
            foreach (var ce in condsEl.Elements("item"))
            {
                var cv = ce.Element("conditionValue");
                string valType = cv?.Element("type")?.Value?.Trim() ?? "";
                string valText = ExtractConditionValueText(cv);
                item.Conditions.Add(new WfpFilterConditionItem
                {
                    FieldKey  = ce.Element("fieldKey")?.Value?.Trim() ?? "",
                    MatchType = ce.Element("matchType")?.Value?.Trim() ?? "",
                    ValueType = valType,
                    ValueText = valText,
                    RawXml    = ce.ToString(SaveOptions.DisableFormatting)
                });
            }
        }

        // Check if automatic re-enable via FwpmFilterAdd0 can reconstruct all conditions losslessly
        var unsupported = item.Conditions
            .Select(c => c.ValueType)
            .Where(t => !IsSupportedConditionType(t))
            .Distinct()
            .ToList();

        if (unsupported.Count > 0)
        {
            item.CanAutoRestore = false;
            item.RestoreNote = $"Uses advanced condition type(s): {string.Join(", ", unsupported)}. XML will be backed up, but restoring may require restarting the owning service.";
        }
        else if (item.ActionType.Contains("CALLOUT", StringComparison.OrdinalIgnoreCase) && string.IsNullOrEmpty(item.CalloutKey))
        {
            item.CanAutoRestore = false;
            item.RestoreNote = "Callout filter missing calloutKey — restoring may require restarting the owning service.";
        }

        return item;
    }

    private static bool IsSupportedConditionType(string valType) => valType switch
    {
        "FWP_EMPTY" or "" => true,
        "FWP_UINT8" or "FWP_UINT16" or "FWP_UINT32" or "FWP_UINT64" => true,
        "FWP_V4_ADDR_MASK" or "FWP_V6_ADDR_MASK" => true,
        "FWP_RANGE_TYPE" => true,
        "FWP_BYTE_BLOB_TYPE" => true,
        "FWP_BYTE_ARRAY16_TYPE" => true,
        "FWP_UNICODE_STRING_TYPE" => true,
        _ => false
    };

    private static string ExtractWeightText(XElement? el)
    {
        if (el == null) return "";
        foreach (var child in el.Elements())
        {
            if (child.Name.LocalName != "type" && !string.IsNullOrWhiteSpace(child.Value))
                return child.Value.Trim();
        }
        return "";
    }

    private static string ExtractConditionValueText(XElement? cv)
    {
        if (cv == null) return "";
        string t = cv.Element("type")?.Value?.Trim() ?? "";
        return t switch
        {
            "FWP_V4_ADDR_MASK" => FormatV4Mask(cv.Element("v4AddrMask")),
            "FWP_V6_ADDR_MASK" => $"{cv.Element("v6AddrMask")?.Element("addr")?.Value}/{cv.Element("v6AddrMask")?.Element("prefixLength")?.Value}",
            "FWP_RANGE_TYPE"   => $"{ExtractScalarText(cv.Element("rangeValue")?.Element("valueLow"))}–{ExtractScalarText(cv.Element("rangeValue")?.Element("valueHigh"))}",
            "FWP_BYTE_BLOB_TYPE" => TryDecodeAppIdBlob(cv.Element("byteBlob")?.Element("data")?.Value),
            _ => ExtractScalarText(cv)
        };
    }

    private static string FormatV4Mask(XElement? el)
    {
        if (el == null) return "";
        string addr = el.Element("addr")?.Value?.Trim() ?? "";
        string mask = el.Element("mask")?.Value?.Trim() ?? "";
        if (uint.TryParse(addr, out uint a) && uint.TryParse(mask, out uint m))
        {
            // WFP stores IPv4 in host byte order
            var ipBytes = BitConverter.GetBytes(a).Reverse().ToArray();
            var maskBytes = BitConverter.GetBytes(m).Reverse().ToArray();
            return $"{new IPAddress(ipBytes)} / {new IPAddress(maskBytes)}";
        }
        return $"{addr}/{mask}";
    }

    private static string TryDecodeAppIdBlob(string? hex)
    {
        if (string.IsNullOrWhiteSpace(hex)) return "(blob)";
        try
        {
            hex = hex.Replace(" ", "").Trim();
            if (hex.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) hex = hex[2..];
            byte[] bytes = Convert.FromHexString(hex);
            string s = Encoding.Unicode.GetString(bytes).TrimEnd('\0');
            if (s.Contains('\\') && s.All(c => c >= 32 || c == '\0'))
                return Path.GetFileName(s);
            return $"0x{(hex.Length > 16 ? hex[..16] + "…" : hex)}";
        }
        catch { return "(blob)"; }
    }

    private static string ExtractScalarText(XElement? el)
    {
        if (el == null) return "";
        foreach (var child in el.Elements())
        {
            if (child.Name.LocalName != "type")
                return child.Value.Trim();
        }
        return "";
    }

    // ── Disable (snapshot + FwpmFilterDeleteByKey0) ───────────────────────────
    public static (bool ok, string message) DisableFilter(WfpFilterItem item)
    {
        if (!Guid.TryParse(item.FilterKey, out Guid key))
            return (false, "Invalid filter GUID.");

        // Always persist snapshot BEFORE deleting from engine
        var store = LoadDisabledStore();
        item.IsEnabled = false;
        item.DisabledAt = DateTime.Now;
        store.RemoveAll(x => NormalizeGuid(x.FilterKey).Equals(NormalizeGuid(item.FilterKey), StringComparison.OrdinalIgnoreCase));
        store.Add(item);
        SaveDisabledStore(store);

        uint openRes = FwpmEngineOpen0(null, RPC_C_AUTHN_WINNT, IntPtr.Zero, IntPtr.Zero, out IntPtr engine);
        if (openRes != 0)
            return (false, $"FwpmEngineOpen0 failed: {FormatWfpError(openRes)}");

        try
        {
            uint delRes = FwpmFilterDeleteByKey0(engine, ref key);
            if (delRes == 0)
            {
                HistoryLogService.AddLog("WFP Filter Disabled", item.DisplayName, $"Key={item.FilterKey}");
                return (true, item.CanAutoRestore
                    ? $"Disabled '{item.DisplayName}' (backup saved for re-enable)."
                    : $"Disabled '{item.DisplayName}' (XML backed up — note: {item.RestoreNote})");
            }

            // Roll back store entry if engine refused removal
            store.RemoveAll(x => NormalizeGuid(x.FilterKey).Equals(NormalizeGuid(item.FilterKey), StringComparison.OrdinalIgnoreCase));
            SaveDisabledStore(store);
            item.IsEnabled = true;
            item.DisabledAt = null;
            return (false, $"BFE refused to disable '{item.DisplayName}': {FormatWfpError(delRes)}");
        }
        finally
        {
            FwpmEngineClose0(engine);
        }
    }

    // ── Re-enable (restore exact FWPM_FILTER0 from saved snapshot) ────────────
    public static (bool ok, string message) EnableFilter(WfpFilterItem item)
    {
        if (!Guid.TryParse(item.FilterKey, out Guid filterKey))
            return (false, "Invalid filter GUID.");
        if (!Guid.TryParse(item.LayerKey, out Guid layerKey))
            return (false, $"Cannot restore filter: unknown layer GUID '{item.LayerKey}'.");
        if (!Guid.TryParse(item.SubLayerKey, out Guid subLayerKey))
            subLayerKey = Guid.Empty;

        uint openRes = FwpmEngineOpen0(null, RPC_C_AUTHN_WINNT, IntPtr.Zero, IntPtr.Zero, out IntPtr engine);
        if (openRes != 0)
            return (false, $"FwpmEngineOpen0 failed: {FormatWfpError(openRes)}");

        var allocs = new List<IntPtr>();
        try
        {
            IntPtr namePtr = AllocUni(item.Name, allocs);
            IntPtr descPtr = AllocUni(item.Description, allocs);

            IntPtr provPtr = IntPtr.Zero;
            if (Guid.TryParse(item.ProviderKey, out Guid providerKey))
            {
                provPtr = Marshal.AllocHGlobal(Marshal.SizeOf<Guid>());
                allocs.Add(provPtr);
                Marshal.StructureToPtr(providerKey, provPtr, false);
            }

            uint flags = 0;
            foreach (var f in item.Flags)
            {
                if (f.Contains("PERSISTENT", StringComparison.OrdinalIgnoreCase)) flags |= FWPM_FILTER_FLAG_PERSISTENT;
                else if (f.Contains("BOOTTIME", StringComparison.OrdinalIgnoreCase)) flags |= FWPM_FILTER_FLAG_BOOTTIME;
                else if (f.Contains("INDEXED", StringComparison.OrdinalIgnoreCase)) flags |= FWPM_FILTER_FLAG_INDEXED;
                else if (f.Contains("CLEAR_ACTION_RIGHT", StringComparison.OrdinalIgnoreCase)) flags |= FWPM_FILTER_FLAG_CLEAR_ACTION_RIGHT;
                else if (f.Contains("HAS_PROVIDER_CONTEXT", StringComparison.OrdinalIgnoreCase)) flags |= FWPM_FILTER_FLAG_HAS_PROVIDER_CONTEXT;
            }

            var conds = BuildConditions(item.Conditions, allocs, out string? condError);
            if (condError != null)
                return (false, $"Cannot auto-restore '{item.DisplayName}': {condError}");

            IntPtr condsPtr = IntPtr.Zero;
            if (conds.Count > 0)
            {
                int sz = Marshal.SizeOf<FWPM_FILTER_CONDITION0>();
                condsPtr = Marshal.AllocHGlobal(sz * conds.Count);
                allocs.Add(condsPtr);
                for (int i = 0; i < conds.Count; i++)
                    Marshal.StructureToPtr(conds[i], IntPtr.Add(condsPtr, i * sz), false);
            }

            uint actionType = ParseActionType(item.ActionType);
            Guid actionKey = Guid.TryParse(item.CalloutKey, out Guid ck) ? ck : Guid.Empty;

            var weight = BuildWeight(item.WeightType, item.WeightValue, allocs);

            var filter = new FWPM_FILTER0
            {
                filterKey           = filterKey,
                displayData         = new FWPM_DISPLAY_DATA0 { name = namePtr, description = descPtr },
                flags               = flags,
                providerKey         = provPtr,
                layerKey            = layerKey,
                subLayerKey         = subLayerKey,
                weight              = weight,
                numFilterConditions = (uint)conds.Count,
                filterCondition     = condsPtr,
                actionType          = actionType,
                actionKey           = actionKey,
            };

            uint addRes = FwpmFilterAdd0(engine, ref filter, IntPtr.Zero, out ulong filterId);
            if (addRes == 0 || addRes == FWP_E_ALREADY_EXISTS)
            {
                var store = LoadDisabledStore();
                store.RemoveAll(x => NormalizeGuid(x.FilterKey).Equals(NormalizeGuid(item.FilterKey), StringComparison.OrdinalIgnoreCase));
                SaveDisabledStore(store);
                item.IsEnabled = true;
                item.DisabledAt = null;
                if (filterId != 0) item.FilterId = filterId.ToString();
                HistoryLogService.AddLog("WFP Filter Enabled", item.DisplayName, $"Key={item.FilterKey}");
                return (true, $"Re-enabled '{item.DisplayName}'.");
            }

            return (false, $"FwpmFilterAdd0 failed for '{item.DisplayName}': {FormatWfpError(addRes)}");
        }
        finally
        {
            foreach (var p in allocs) Marshal.FreeHGlobal(p);
            FwpmEngineClose0(engine);
        }
    }

    // ── Add Custom WFP Block/Permit Filter ────────────────────────────────────
    public static (bool ok, string message) AddCustomFilter(
        string name,
        bool isOutbound,
        bool isBlock,
        string remoteIp = "",
        int remotePort = 0,
        byte protocol = 0) // 0=Any, 6=TCP, 17=UDP
    {
        if (string.IsNullOrWhiteSpace(name))
            return (false, "Filter name is required.");

        uint openRes = FwpmEngineOpen0(null, RPC_C_AUTHN_WINNT, IntPtr.Zero, IntPtr.Zero, out IntPtr engine);
        if (openRes != 0)
            return (false, $"FwpmEngineOpen0 failed: {FormatWfpError(openRes)}");

        var allocs = new List<IntPtr>();
        try
        {
            var conds = new List<FWPM_FILTER_CONDITION0>();

            if (!string.IsNullOrWhiteSpace(remoteIp) && IPAddress.TryParse(remoteIp.Trim(), out var ip) &&
                ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
            {
                uint addrHost = BitConverter.ToUInt32(ip.GetAddressBytes().Reverse().ToArray(), 0);
                var v4Mask = new FWP_V4_ADDR_AND_MASK { addr = addrHost, mask = 0xFFFFFFFFu };
                IntPtr pMask = Marshal.AllocHGlobal(Marshal.SizeOf<FWP_V4_ADDR_AND_MASK>());
                allocs.Add(pMask);
                Marshal.StructureToPtr(v4Mask, pMask, false);
                conds.Add(new FWPM_FILTER_CONDITION0
                {
                    fieldKey = FWPM_CONDITION_IP_REMOTE_ADDRESS,
                    matchType = FWP_MATCH_EQUAL,
                    valueType = FWP_V4_ADDR_MASK,
                    valueData = pMask
                });
            }

            if (remotePort > 0 && remotePort <= 65535)
            {
                conds.Add(new FWPM_FILTER_CONDITION0
                {
                    fieldKey = FWPM_CONDITION_IP_REMOTE_PORT,
                    matchType = FWP_MATCH_EQUAL,
                    valueType = FWP_UINT16,
                    valueData = new IntPtr((ushort)remotePort)
                });
            }

            if (protocol > 0)
            {
                conds.Add(new FWPM_FILTER_CONDITION0
                {
                    fieldKey = FWPM_CONDITION_IP_PROTOCOL,
                    matchType = FWP_MATCH_EQUAL,
                    valueType = FWP_UINT8,
                    valueData = new IntPtr(protocol)
                });
            }

            IntPtr condsPtr = IntPtr.Zero;
            if (conds.Count > 0)
            {
                int sz = Marshal.SizeOf<FWPM_FILTER_CONDITION0>();
                condsPtr = Marshal.AllocHGlobal(sz * conds.Count);
                allocs.Add(condsPtr);
                for (int i = 0; i < conds.Count; i++)
                    Marshal.StructureToPtr(conds[i], IntPtr.Add(condsPtr, i * sz), false);
            }

            string fullName = name.StartsWith("WinNetControl", StringComparison.OrdinalIgnoreCase)
                ? name : $"WinNetControl WFP: {name}";

            var filter = new FWPM_FILTER0
            {
                filterKey           = Guid.NewGuid(),
                displayData         = new FWPM_DISPLAY_DATA0
                {
                    name        = AllocUni(fullName, allocs),
                    description = AllocUni("Created by WinNetControl WFP Manager", allocs)
                },
                flags               = FWPM_FILTER_FLAG_PERSISTENT,
                layerKey            = isOutbound ? FWPM_LAYER_ALE_AUTH_CONNECT_V4 : FWPM_LAYER_ALE_AUTH_RECV_ACCEPT_V4,
                subLayerKey         = Guid.Empty, // universal sublayer
                weight              = new FWP_VALUE0 { type = FWP_EMPTY }, // auto weight
                numFilterConditions = (uint)conds.Count,
                filterCondition     = condsPtr,
                actionType          = isBlock ? FWP_ACTION_BLOCK : FWP_ACTION_PERMIT,
                actionKey           = Guid.Empty
            };

            uint res = FwpmFilterAdd0(engine, ref filter, IntPtr.Zero, out ulong id);
            if (res == 0)
            {
                HistoryLogService.AddLog("WFP Filter Added", fullName, $"Id={id}, Action={(isBlock ? "BLOCK" : "PERMIT")}");
                return (true, $"Added WFP filter '{fullName}' (ID {id}).");
            }
            return (false, $"FwpmFilterAdd0 failed: {FormatWfpError(res)}");
        }
        finally
        {
            foreach (var p in allocs) Marshal.FreeHGlobal(p);
            FwpmEngineClose0(engine);
        }
    }

    // ── Permanently Delete Filter (engine + backup store) ─────────────────────
    public static (bool ok, string message) DeleteFilterPermanently(WfpFilterItem item)
    {
        if (!Guid.TryParse(item.FilterKey, out Guid key))
            return (false, "Invalid filter GUID.");

        if (item.IsEnabled)
        {
            uint openRes = FwpmEngineOpen0(null, RPC_C_AUTHN_WINNT, IntPtr.Zero, IntPtr.Zero, out IntPtr engine);
            if (openRes != 0)
                return (false, $"FwpmEngineOpen0 failed: {FormatWfpError(openRes)}");
            try
            {
                uint delRes = FwpmFilterDeleteByKey0(engine, ref key);
                if (delRes != 0 && delRes != FWP_E_FILTER_NOT_FOUND)
                    return (false, $"FwpmFilterDeleteByKey0 failed: {FormatWfpError(delRes)}");
            }
            finally { FwpmEngineClose0(engine); }
        }

        var store = LoadDisabledStore();
        store.RemoveAll(x => NormalizeGuid(x.FilterKey).Equals(NormalizeGuid(item.FilterKey), StringComparison.OrdinalIgnoreCase));
        SaveDisabledStore(store);

        HistoryLogService.AddLog("WFP Filter Deleted", item.DisplayName, $"Key={item.FilterKey}");
        return (true, $"Deleted filter '{item.DisplayName}'.");
    }

    // ── Snapshot Store Helpers ────────────────────────────────────────────────
    public static List<WfpFilterItem> LoadDisabledStore()
    {
        try
        {
            if (!File.Exists(StorePath)) return new List<WfpFilterItem>();
            string json = File.ReadAllText(StorePath);
            return JsonSerializer.Deserialize<List<WfpFilterItem>>(json) ?? new List<WfpFilterItem>();
        }
        catch { return new List<WfpFilterItem>(); }
    }

    private static void SaveDisabledStore(List<WfpFilterItem> items)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(StorePath)!);
            File.WriteAllText(StorePath, JsonSerializer.Serialize(items, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception ex) { Debug.WriteLine($"[WfpFilterService] Save store failed: {ex.Message}"); }
    }

    private static string NormalizeGuid(string g) => g.Trim().Trim('{', '}');

    // ── XML -> Native Struct Rebuilders ───────────────────────────────────────
    private static FWP_VALUE0 BuildWeight(string weightType, string weightValue, List<IntPtr> allocs)
    {
        if (weightType.Contains("UINT8", StringComparison.OrdinalIgnoreCase) && byte.TryParse(weightValue, out byte b))
            return new FWP_VALUE0 { type = FWP_UINT8, value = new IntPtr(b) };
        if (weightType.Contains("UINT64", StringComparison.OrdinalIgnoreCase) && ulong.TryParse(weightValue, out ulong u64))
        {
            IntPtr p = Marshal.AllocHGlobal(8);
            allocs.Add(p);
            Marshal.WriteInt64(p, unchecked((long)u64));
            return new FWP_VALUE0 { type = FWP_UINT64, value = p };
        }
        return new FWP_VALUE0 { type = FWP_EMPTY };
    }

    private static List<FWPM_FILTER_CONDITION0> BuildConditions(
        List<WfpFilterConditionItem> items, List<IntPtr> allocs, out string? error)
    {
        error = null;
        var list = new List<FWPM_FILTER_CONDITION0>();
        foreach (var c in items)
        {
            if (!Guid.TryParse(c.FieldKey, out Guid fk))
            {
                error = $"Unknown condition field key '{c.FieldKey}'.";
                return list;
            }
            if (string.IsNullOrWhiteSpace(c.RawXml))
            {
                error = "Missing raw XML for condition.";
                return list;
            }

            var el = XElement.Parse(c.RawXml);
            var cv = el.Element("conditionValue");
            string vt = cv?.Element("type")?.Value?.Trim() ?? "FWP_EMPTY";

            var cond = new FWPM_FILTER_CONDITION0
            {
                fieldKey = fk,
                matchType = ParseMatchType(c.MatchType)
            };

            switch (vt)
            {
                case "FWP_EMPTY":
                    cond.valueType = FWP_EMPTY;
                    break;
                case "FWP_UINT8":
                    cond.valueType = FWP_UINT8;
                    cond.valueData = new IntPtr(byte.Parse(cv!.Element("uint8")!.Value.Trim()));
                    break;
                case "FWP_UINT16":
                    cond.valueType = FWP_UINT16;
                    cond.valueData = new IntPtr(ushort.Parse(cv!.Element("uint16")!.Value.Trim()));
                    break;
                case "FWP_UINT32":
                    cond.valueType = FWP_UINT32;
                    cond.valueData = new IntPtr(unchecked((int)uint.Parse(cv!.Element("uint32")!.Value.Trim())));
                    break;
                case "FWP_UINT64":
                {
                    cond.valueType = FWP_UINT64;
                    IntPtr p = Marshal.AllocHGlobal(8);
                    allocs.Add(p);
                    Marshal.WriteInt64(p, unchecked((long)ulong.Parse(cv!.Element("uint64")!.Value.Trim())));
                    cond.valueData = p;
                    break;
                }
                case "FWP_V4_ADDR_MASK":
                {
                    var m = cv!.Element("v4AddrMask")!;
                    var s = new FWP_V4_ADDR_AND_MASK
                    {
                        addr = uint.Parse(m.Element("addr")!.Value.Trim()),
                        mask = uint.Parse(m.Element("mask")!.Value.Trim())
                    };
                    IntPtr p = Marshal.AllocHGlobal(Marshal.SizeOf<FWP_V4_ADDR_AND_MASK>());
                    allocs.Add(p);
                    Marshal.StructureToPtr(s, p, false);
                    cond.valueType = FWP_V4_ADDR_MASK;
                    cond.valueData = p;
                    break;
                }
                case "FWP_V6_ADDR_MASK":
                {
                    var m = cv!.Element("v6AddrMask")!;
                    var ipBytes = IPAddress.Parse(m.Element("addr")!.Value.Trim()).GetAddressBytes();
                    byte prefix = byte.Parse(m.Element("prefixLength")!.Value.Trim());
                    IntPtr p = Marshal.AllocHGlobal(20); // 16 addr + 1 prefix + 3 pad
                    allocs.Add(p);
                    Marshal.Copy(ipBytes, 0, p, 16);
                    Marshal.WriteByte(p, 16, prefix);
                    cond.valueType = FWP_V6_ADDR_MASK;
                    cond.valueData = p;
                    break;
                }
                case "FWP_BYTE_BLOB_TYPE":
                {
                    string hex = (cv!.Element("byteBlob")?.Element("data")?.Value ?? "").Replace(" ", "").Trim();
                    if (hex.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) hex = hex[2..];
                    byte[] data = hex.Length > 0 ? Convert.FromHexString(hex) : Array.Empty<byte>();
                    IntPtr dataPtr = IntPtr.Zero;
                    if (data.Length > 0)
                    {
                        dataPtr = Marshal.AllocHGlobal(data.Length);
                        allocs.Add(dataPtr);
                        Marshal.Copy(data, 0, dataPtr, data.Length);
                    }
                    IntPtr blobPtr = Marshal.AllocHGlobal(16);
                    allocs.Add(blobPtr);
                    Marshal.WriteInt32(blobPtr, 0, data.Length);
                    Marshal.WriteIntPtr(blobPtr, 8, dataPtr);
                    cond.valueType = FWP_BYTE_BLOB_TYPE;
                    cond.valueData = blobPtr;
                    break;
                }
                case "FWP_BYTE_ARRAY16_TYPE":
                {
                    string hex = (cv!.Element("byteArray16")?.Value ?? "").Replace(" ", "").Trim();
                    if (hex.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) hex = hex[2..];
                    byte[] data = Convert.FromHexString(hex);
                    IntPtr p = Marshal.AllocHGlobal(16);
                    allocs.Add(p);
                    Marshal.Copy(data, 0, p, Math.Min(16, data.Length));
                    cond.valueType = FWP_BYTE_ARRAY16_TYPE;
                    cond.valueData = p;
                    break;
                }
                case "FWP_UNICODE_STRING_TYPE":
                {
                    cond.valueType = FWP_UNICODE_STRING_TYPE;
                    cond.valueData = AllocUni(cv!.Element("unicodeString")?.Value ?? "", allocs);
                    break;
                }
                case "FWP_RANGE_TYPE":
                {
                    var rng = cv!.Element("rangeValue")!;
                    var low  = BuildSimpleValue(rng.Element("valueLow"), allocs, out string? le);
                    if (le != null) { error = le; return list; }
                    var high = BuildSimpleValue(rng.Element("valueHigh"), allocs, out string? he);
                    if (he != null) { error = he; return list; }
                    IntPtr p = Marshal.AllocHGlobal(32); // two FWP_VALUE0 (16 each)
                    allocs.Add(p);
                    Marshal.StructureToPtr(low, p, false);
                    Marshal.StructureToPtr(high, IntPtr.Add(p, 16), false);
                    cond.valueType = FWP_RANGE_TYPE;
                    cond.valueData = p;
                    break;
                }
                default:
                    error = $"Unsupported condition value type '{vt}'.";
                    return list;
            }

            list.Add(cond);
        }
        return list;
    }

    private static FWP_VALUE0 BuildSimpleValue(XElement? el, List<IntPtr> allocs, out string? error)
    {
        error = null;
        string vt = el?.Element("type")?.Value?.Trim() ?? "FWP_EMPTY";
        return vt switch
        {
            "FWP_UINT8"  => new FWP_VALUE0 { type = FWP_UINT8,  value = new IntPtr(byte.Parse(el!.Element("uint8")!.Value.Trim())) },
            "FWP_UINT16" => new FWP_VALUE0 { type = FWP_UINT16, value = new IntPtr(ushort.Parse(el!.Element("uint16")!.Value.Trim())) },
            "FWP_UINT32" => new FWP_VALUE0 { type = FWP_UINT32, value = new IntPtr(unchecked((int)uint.Parse(el!.Element("uint32")!.Value.Trim()))) },
            "FWP_UINT64" => AllocU64Value(ulong.Parse(el!.Element("uint64")!.Value.Trim()), allocs),
            _ => SetError(out error, $"Unsupported range bound type '{vt}'.")
        };
    }

    private static FWP_VALUE0 AllocU64Value(ulong v, List<IntPtr> allocs)
    {
        IntPtr p = Marshal.AllocHGlobal(8);
        allocs.Add(p);
        Marshal.WriteInt64(p, unchecked((long)v));
        return new FWP_VALUE0 { type = FWP_UINT64, value = p };
    }

    private static FWP_VALUE0 SetError(out string? err, string msg)
    {
        err = msg;
        return new FWP_VALUE0();
    }

    private static IntPtr AllocUni(string? text, List<IntPtr> allocs)
    {
        IntPtr p = Marshal.StringToHGlobalUni(text ?? "");
        allocs.Add(p);
        return p;
    }

    private static uint ParseMatchType(string m) => m switch
    {
        "FWP_MATCH_EQUAL"                    => 0,
        "FWP_MATCH_GREATER"                  => 1,
        "FWP_MATCH_LESS"                     => 2,
        "FWP_MATCH_GREATER_OR_EQUAL"         => 3,
        "FWP_MATCH_LESS_OR_EQUAL"            => 4,
        "FWP_MATCH_RANGE"                    => 5,
        "FWP_MATCH_FLAGS_ALL_SET"            => 6,
        "FWP_MATCH_FLAGS_ANY_SET"            => 7,
        "FWP_MATCH_FLAGS_NONE_SET"           => 8,
        "FWP_MATCH_EQUAL_CASE_INSENSITIVE"   => 9,
        "FWP_MATCH_NOT_EQUAL"                => 10,
        "FWP_MATCH_PREFIX"                   => 11,
        "FWP_MATCH_NOT_PREFIX"               => 12,
        _                                    => 0
    };

    private static uint ParseActionType(string a) => a switch
    {
        var x when x.Contains("CALLOUT_TERMINATING", StringComparison.OrdinalIgnoreCase) => FWP_ACTION_CALLOUT_TERMINATING,
        var x when x.Contains("CALLOUT_INSPECTION",  StringComparison.OrdinalIgnoreCase) => FWP_ACTION_CALLOUT_INSPECTION,
        var x when x.Contains("CALLOUT_UNKNOWN",     StringComparison.OrdinalIgnoreCase) => FWP_ACTION_CALLOUT_UNKNOWN,
        var x when x.Contains("BLOCK",               StringComparison.OrdinalIgnoreCase) => FWP_ACTION_BLOCK,
        var x when x.Contains("PERMIT",              StringComparison.OrdinalIgnoreCase) => FWP_ACTION_PERMIT,
        _ => FWP_ACTION_BLOCK
    };

    private static string FormatWfpError(uint code) => code switch
    {
        0x5        => "ERROR_ACCESS_DENIED (0x5) — run as Administrator or filter is protected by BFE/AV.",
        0x80320003 => "FWP_E_FILTER_NOT_FOUND (0x80320003) — filter no longer exists in engine.",
        0x80320009 => "FWP_E_ALREADY_EXISTS (0x80320009) — filter already active.",
        0x80320012 => "FWP_E_BUILT_IN_NAME (0x80320012) — protected built-in name.",
        0x8032001D => "FWP_E_DYNAMIC_SESSION_IN_PROGRESS (0x8032001D).",
        0x80320016 => "FWP_E_CALLOUT_NOT_FOUND (0x80320016) — owning callout driver is not loaded.",
        0x80320022 => "FWP_E_PROVIDER_NOT_FOUND (0x80320022) — owning provider is not registered.",
        0x80320024 => "FWP_E_SUBLAYER_NOT_FOUND (0x80320024) — owning sublayer is not registered.",
        _          => $"Win32/WFP error 0x{code:X8}"
    };

    // ── Native Constants & P/Invoke (fwpuclnt.dll, x64 verified layout) ───────
    private const uint RPC_C_AUTHN_WINNT                 = 10;
    private const uint FWP_E_FILTER_NOT_FOUND            = 0x80320003;
    private const uint FWP_E_ALREADY_EXISTS              = 0x80320009;

    private const uint FWPM_FILTER_FLAG_PERSISTENT          = 0x00000001;
    private const uint FWPM_FILTER_FLAG_BOOTTIME            = 0x00000002;
    private const uint FWPM_FILTER_FLAG_HAS_PROVIDER_CONTEXT= 0x00000004;
    private const uint FWPM_FILTER_FLAG_CLEAR_ACTION_RIGHT  = 0x00000008;
    private const uint FWPM_FILTER_FLAG_INDEXED             = 0x00000020;

    private const uint FWP_EMPTY                 = 0;
    private const uint FWP_UINT8                 = 1;
    private const uint FWP_UINT16                = 2;
    private const uint FWP_UINT32                = 3;
    private const uint FWP_UINT64                = 4;
    private const uint FWP_BYTE_ARRAY16_TYPE     = 11;
    private const uint FWP_BYTE_BLOB_TYPE        = 12;
    private const uint FWP_UNICODE_STRING_TYPE   = 14;
    private const uint FWP_V4_ADDR_MASK          = 0x100;
    private const uint FWP_V6_ADDR_MASK          = 0x101;
    private const uint FWP_RANGE_TYPE            = 0x102;

    private const uint FWP_MATCH_EQUAL           = 0;

    private const uint FWP_ACTION_BLOCK               = 0x00001001;
    private const uint FWP_ACTION_PERMIT              = 0x00001002;
    private const uint FWP_ACTION_CALLOUT_TERMINATING = 0x00005003;
    private const uint FWP_ACTION_CALLOUT_INSPECTION  = 0x00006004;
    private const uint FWP_ACTION_CALLOUT_UNKNOWN     = 0x00007005;

    [StructLayout(LayoutKind.Sequential)]
    private struct FWPM_DISPLAY_DATA0
    {
        public IntPtr name;
        public IntPtr description;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FWP_BYTE_BLOB
    {
        public uint size;
        public IntPtr data;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FWP_VALUE0
    {
        public uint type;
        public IntPtr value;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FWP_V4_ADDR_AND_MASK
    {
        public uint addr;
        public uint mask;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FWPM_FILTER_CONDITION0
    {
        public Guid fieldKey;
        public uint matchType;
        public uint valueType;
        public IntPtr valueData;
    }

    // Explicit x64 ABI layout (200 bytes) matching Windows SDK fwpmtypes.h
    [StructLayout(LayoutKind.Explicit, Size = 200)]
    private struct FWPM_FILTER0
    {
        [FieldOffset(0)]   public Guid filterKey;
        [FieldOffset(16)]  public FWPM_DISPLAY_DATA0 displayData;
        [FieldOffset(32)]  public uint flags;
        [FieldOffset(40)]  public IntPtr providerKey;
        [FieldOffset(48)]  public FWP_BYTE_BLOB providerData;
        [FieldOffset(64)]  public Guid layerKey;
        [FieldOffset(80)]  public Guid subLayerKey;
        [FieldOffset(96)]  public FWP_VALUE0 weight;
        [FieldOffset(112)] public uint numFilterConditions;
        [FieldOffset(120)] public IntPtr filterCondition;
        [FieldOffset(128)] public uint actionType;
        [FieldOffset(132)] public Guid actionKey;
        [FieldOffset(152)] public ulong rawContext;
        [FieldOffset(168)] public IntPtr reserved;
        [FieldOffset(176)] public ulong filterId;
        [FieldOffset(184)] public FWP_VALUE0 effectiveWeight;
    }

    [DllImport("fwpuclnt.dll", CharSet = CharSet.Unicode)]
    private static extern uint FwpmEngineOpen0(
        string? serverName, uint authnService, IntPtr authIdentity, IntPtr session, out IntPtr engineHandle);

    [DllImport("fwpuclnt.dll")]
    private static extern uint FwpmEngineClose0(IntPtr engineHandle);

    [DllImport("fwpuclnt.dll")]
    private static extern uint FwpmFilterDeleteByKey0(IntPtr engineHandle, ref Guid filterKey);

    [DllImport("fwpuclnt.dll")]
    private static extern uint FwpmFilterAdd0(
        IntPtr engineHandle, ref FWPM_FILTER0 filter, IntPtr sd, out ulong id);
}
