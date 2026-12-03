using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;

namespace CrcCompanion.Core
{
    /// <summary>
    /// One line from the CRC bridge (src/CrcBridge): a target / track CRC just received from vNAS, or a hello / ping.
    /// Kinds: EramTarget, EramTrack, StarsTrack, AsdexTarget, AsdexTrack, TowerCabAircraft, GroundTarget; hello; del; ping.
    /// </summary>
    public sealed class BridgeReport
    {
        public string Kind = "";
        public DateTime Utc;             // when CRC received it (the bridge's clock = this PC's)
        public string Category = "", Facility = "";
        public string Id = "", AircraftId = "", Callsign = "";
        public LatLon Pos;
        public double? Alt, Gs, Track, Heading;
        public int? Code;
        public string Owner = "", OwnerSector = "", OwnerFacility = "";
        /// <summary>Tracks: the sector a handoff is out to ("" = none).</summary>
        public string HandoffOwner = "", HandoffSector = "", HandoffFacility = "";
        public bool? Correlated;
        /// <summary>ERAM tracks: "" (normal), "Coasting" (no target tied to it) or "Frozen".</summary>
        public string TrackStatus = "";
        /// <summary>ERAM targets: no beacon code at all (CRC's field E NONE).</summary>
        public bool NoCode;
        // fb: CRC's ERAM Feedback Area changed (its lines, joined by newlines; Err = shown as an error).
        public string Text = "";
        public bool Err;
        /// <summary>ERAM tracks: the sectors with CRC's VCI ("on frequency", `//`) on; null when not sent (older bridge).</summary>
        public string[]? OnFreq;
        /// <summary>ERAM tracks: pointouts not yet cleared (from / to facility and sector, acknowledged).</summary>
        public List<(string Id, string FromFac, string FromSec, string ToFac, string ToSec, bool Ack)> Pointouts = new();
        /// <summary>FlightPlan: CRC's computer id (field D).</summary>
        public string Cid = "";
        /// <summary>EramDataBlock: CRC's leader direction (numeric keypad, 5 = default) and length (0-3, 5 = default).</summary>
        public int? LeaderDir, LeaderLen;
        public bool HasPos;
        public bool NonCritical;
        // tx: a transmission CRC heard (Callsign on frequency TxFreq, Hz as CRC keeps it); TxEndUtc null = still talking.
        public int TxFreq;
        public DateTime TxStartUtc;
        public DateTime? TxEndUtc;
        // hello
        public int Protocol;
        public string CrcVersion = "", Status = "";

        /// <summary>The aircraft's callsign: the track's callsign when it has one, else vNAS's aircraft id.</summary>
        public string Key => Callsign.Length > 0 ? Callsign : AircraftId;

        public bool IsPosition => HasPos && Kind != "hello" && Kind != "del" && Kind != "ping" && Kind != "FlightPlan" && Key.Length > 0;

        /// <summary>A track (ERAM / STARS): carries the owner and handoff.</summary>
        public bool IsTrack => Kind == "EramTrack" || Kind == "StarsTrack";

        /// <summary>
        /// The altitude in feet. vNAS may send some altitudes in hundreds of feet: a value under 1000 when the VATSIM
        /// feed has the aircraft well above that is read as hundreds.
        /// </summary>
        public static int AltitudeFeet(double raw, int feedAltitudeFt)
        {
            if (raw > 0 && raw < 1000 && feedAltitudeFt >= 3000 && Math.Abs(raw * 100 - feedAltitudeFt) < Math.Abs(raw - feedAltitudeFt))
                return (int)Math.Round(raw * 100);
            return (int)Math.Round(raw);
        }

        public static BridgeReport? Parse(string line)
        {
            if (string.IsNullOrWhiteSpace(line)) return null;
            try
            {
                using var doc = JsonDocument.Parse(line);
                var e = doc.RootElement;
                var r = new BridgeReport { Kind = S(e, "k") };
                if (r.Kind.Length == 0) return null;
                if (e.TryGetProperty("t", out var t) && t.TryGetInt64(out var ms)) r.Utc = DateTimeOffset.FromUnixTimeMilliseconds(ms).UtcDateTime;
                r.Category = S(e, "cat"); r.Facility = S(e, "fac");
                r.Id = S(e, "id"); r.AircraftId = S(e, "ac"); r.Callsign = S(e, "cs");
                if (e.TryGetProperty("lat", out var la) && e.TryGetProperty("lon", out var lo)) { r.Pos = new LatLon(la.GetDouble(), lo.GetDouble()); r.HasPos = true; }
                r.Alt = D(e, "alt"); r.Gs = D(e, "gs"); r.Track = D(e, "trk"); r.Heading = D(e, "hdg");
                var code = D(e, "code"); r.Code = code == null ? null : (int)code.Value;
                r.Owner = S(e, "own"); r.OwnerSector = S(e, "osec"); r.OwnerFacility = S(e, "ofac");
                r.HandoffOwner = S(e, "hown"); r.HandoffSector = S(e, "hsec"); r.HandoffFacility = S(e, "hfac");
                if (e.TryGetProperty("corr", out var co) && (co.ValueKind == JsonValueKind.True || co.ValueKind == JsonValueKind.False)) r.Correlated = co.GetBoolean();
                r.Cid = S(e, "cid");
                r.TrackStatus = S(e, "ts");
                if (D(e, "ldr") is double ldr) r.LeaderDir = (int)ldr;
                if (D(e, "ll") is double ll) r.LeaderLen = (int)ll;
                r.Text = S(e, "txt");
                r.Err = e.TryGetProperty("err", out var er) && er.ValueKind == JsonValueKind.True;
                r.NoCode = e.TryGetProperty("nocode", out var ncd) && ncd.ValueKind == JsonValueKind.True;
                if (e.TryGetProperty("onf", out var onf) && onf.ValueKind == JsonValueKind.Array)
                    r.OnFreq = onf.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString() ?? "").ToArray();
                if (e.TryGetProperty("po", out var po) && po.ValueKind == JsonValueKind.Array)
                    foreach (var x in po.EnumerateArray())
                        r.Pointouts.Add((S(x, "id"), S(x, "ffac"), S(x, "fsec"), S(x, "tfac"), S(x, "tsec"),
                            x.TryGetProperty("ack", out var ak) && ak.ValueKind == JsonValueKind.True));
                r.NonCritical = e.TryGetProperty("nc", out var nc) && nc.ValueKind == JsonValueKind.True;
                r.Protocol = (int)(D(e, "v") ?? 0);
                r.CrcVersion = S(e, "crc"); r.Status = S(e, "status");
                if (r.Kind == "tx")
                {
                    r.TxFreq = (int)(D(e, "f") ?? 0);
                    if (D(e, "st") is double st) r.TxStartUtc = DateTimeOffset.FromUnixTimeMilliseconds((long)st).UtcDateTime;
                    if (D(e, "et") is double et) r.TxEndUtc = DateTimeOffset.FromUnixTimeMilliseconds((long)et).UtcDateTime;
                }
                return r;
            }
            catch (JsonException) { return null; }
        }

        private static string S(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
        private static double? D(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : null;
    }
}
