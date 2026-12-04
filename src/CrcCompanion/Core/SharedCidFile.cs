using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;

namespace CrcCompanion.Core
{
    /// <summary>
    /// The CRC CIDs handed to vUSALink App / vUSALink-Lite: %LOCALAPPDATA%\vUSALinkApp\eramv2-cids.json,
    /// [{cid, callsign, sector, at}]. The app imports that file whenever it changes (it was made for ERAMv2's QF
    /// readouts), checks each pair against VATSIM and adds it to its own CIDs, so a "/U" command with a CID works
    /// without a QF first. ERAMv2 may write the same file: its pairs are kept unless the bridge has the same
    /// callsign or CID.
    /// </summary>
    public static class SharedCidFile
    {
        /// <summary>vUSALink ignores pairs older than 12 hours; ERAMv2's older pairs are dropped too.</summary>
        public static readonly TimeSpan Keep = TimeSpan.FromHours(12);

        /// <summary>
        /// The file's new text: the bridge's CIDs, plus the rows already in the file (ERAMv2's) for other flights.
        /// Each pair keeps the time the bridge learned it, so rewriting the file doesn't make the app take it again.
        /// </summary>
        public static string Merge(string? existingJson, IEnumerable<BridgeCids.Entry> bridge, DateTime nowUtc)
        {
            var rows = new List<Dictionary<string, string>>();
            var callsigns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var cids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var e in bridge.Where(e => e.Cid.Length == 3 && e.Callsign.Length > 0).OrderBy(e => e.Callsign, StringComparer.Ordinal))
            {
                if (!callsigns.Add(e.Callsign) || !cids.Add(e.Cid)) continue;
                rows.Add(Row(e.Cid, e.Callsign, e.Sector, e.At));
            }
            foreach (var r in Rows(existingJson))
            {
                if (callsigns.Contains(r.Callsign) || cids.Contains(r.Cid) || nowUtc - r.At > Keep) continue;
                callsigns.Add(r.Callsign);
                cids.Add(r.Cid);
                rows.Add(Row(r.Cid, r.Callsign, r.Sector, r.At));
            }
            return JsonSerializer.Serialize(rows, new JsonSerializerOptions { WriteIndented = true });
        }

        private static Dictionary<string, string> Row(string cid, string callsign, string sector, DateTime at) => new Dictionary<string, string>
        {
            ["cid"] = cid.ToUpperInvariant(),
            ["callsign"] = callsign.ToUpperInvariant(),
            ["sector"] = (sector ?? "").ToUpperInvariant(),
            ["at"] = DateTime.SpecifyKind(at, DateTimeKind.Utc).ToString("o", CultureInfo.InvariantCulture),
        };

        private sealed class Existing { public string Cid = "", Callsign = "", Sector = ""; public DateTime At; }

        private static IEnumerable<Existing> Rows(string? json)
        {
            var list = new List<Existing>();
            if (string.IsNullOrWhiteSpace(json)) return list;
            try
            {
                using var doc = JsonDocument.Parse(json);
                if (doc.RootElement.ValueKind != JsonValueKind.Array) return list;
                foreach (var o in doc.RootElement.EnumerateArray())
                {
                    if (o.ValueKind != JsonValueKind.Object) continue;
                    string S(string n) => o.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? (v.GetString() ?? "").Trim() : "";
                    var cid = S("cid");
                    var cs = S("callsign");
                    if (cid.Length != 3 || cs.Length == 0) continue;
                    if (!DateTime.TryParse(S("at"), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var at)) continue;
                    list.Add(new Existing { Cid = cid, Callsign = cs, Sector = S("sector"), At = at.ToUniversalTime() });
                }
            }
            catch (JsonException) { }
            return list;
        }
    }
}
