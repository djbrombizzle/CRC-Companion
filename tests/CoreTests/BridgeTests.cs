using System;
using CrcCompanion.Core;

internal static class BridgeTests
{
    public static void Run(Action<string, bool, string> check, Action<string, object?, object?> eq)
    {
        var r = BridgeReport.Parse("{\"t\":1795000000000,\"k\":\"StarsTrack\",\"cat\":\"StarsTracks\",\"fac\":\"PCT\",\"id\":\"t1\",\"ac\":\"AAL123\",\"lat\":38.95,\"lon\":-77.45,\"alt\":4200,\"gs\":210,\"trk\":12.5,\"code\":4521,\"own\":\"IAD_APP\",\"osec\":\"IR\",\"nc\":true}")!;
        eq("bridge: kind", "StarsTrack", r.Kind);
        eq("bridge: key from aircraft id", "AAL123", r.Key);
        eq("bridge: facility", "PCT", r.Facility);
        check("bridge: position", Math.Abs(r.Pos.Lat - 38.95) < 1e-9 && Math.Abs(r.Pos.Lon + 77.45) < 1e-9, r.Pos.ToString());
        eq("bridge: altitude", 4200.0, r.Alt);
        eq("bridge: track", 12.5, r.Track);
        eq("bridge: no heading", null, r.Heading);
        eq("bridge: code", 4521, r.Code);
        eq("bridge: owner sector", "IR", r.OwnerSector);
        check("bridge: non-critical", r.NonCritical, "");
        eq("bridge: time", DateTimeOffset.FromUnixTimeMilliseconds(1795000000000).UtcDateTime, r.Utc);
        check("bridge: is position", r.IsPosition, "");

        var a = BridgeReport.Parse("{\"t\":1,\"k\":\"AsdexTrack\",\"ac\":\"x1\",\"cs\":\"DAL5\",\"lat\":1,\"lon\":2}")!;
        eq("bridge: callsign wins over aircraft id", "DAL5", a.Key);

        var h = BridgeReport.Parse("{\"t\":1,\"k\":\"hello\",\"v\":1,\"crc\":\"2.18.3.0\",\"status\":\"OK\"}")!;
        eq("bridge: hello status", "OK", h.Status);
        eq("bridge: hello version", "2.18.3.0", h.CrcVersion);
        eq("bridge: hello protocol", 1, h.Protocol);
        check("bridge: hello is not a position", !h.IsPosition, "");

        var fp = BridgeReport.Parse("{\"t\":1,\"k\":\"FlightPlan\",\"ac\":\"AAL123\",\"cid\":\"4A2\"}")!;
        eq("bridge: flight plan cid", "4A2", fp.Cid);
        check("bridge: flight plan is not a position", !fp.IsPosition, "");
        var tr = BridgeReport.Parse("{\"t\":1,\"k\":\"EramTrack\",\"ac\":\"AAL123\",\"own\":\"DC_32_CTR\",\"osec\":\"32\",\"ofac\":\"ZDC\",\"hsec\":\"30\",\"hfac\":\"ZDC\",\"corr\":true}")!;
        check("bridge: track", tr.IsTrack, "");
        eq("bridge: handoff sector", "30", tr.HandoffSector);
        eq("bridge: correlated", true, tr.Correlated);
        check("bridge: track without position is not a position", !tr.IsPosition, "");
        eq("bridge: normal track status", "", tr.TrackStatus);
        var db = BridgeReport.Parse("{\"t\":1,\"k\":\"EramDataBlock\",\"id\":\"d1\",\"ac\":\"AAL123\",\"ldr\":4,\"ll\":2}")!;
        eq("bridge: data block leader direction", 4, db.LeaderDir);
        eq("bridge: data block leader length", 2, db.LeaderLen);
        eq("bridge: data block key", "AAL123", db.Key);
        check("bridge: data block is not a position", !db.IsPosition, "");
        var cst = BridgeReport.Parse("{\"t\":1,\"k\":\"EramTrack\",\"ac\":\"AAL123\",\"ts\":\"Coasting\",\"corr\":false,\"lat\":1,\"lon\":2}")!;
        eq("bridge: coasting track", "Coasting", cst.TrackStatus);
        var tg = BridgeReport.Parse("{\"t\":1,\"k\":\"EramTarget\",\"ac\":\"AAL123\",\"code\":1234,\"lat\":1,\"lon\":2}")!;
        eq("bridge: target code", 1234, tg.Code);
        check("bridge: target with a code", !tg.NoCode, "");
        var nc = BridgeReport.Parse("{\"t\":1,\"k\":\"EramTarget\",\"ac\":\"AAL123\",\"nocode\":true,\"lat\":1,\"lon\":2}")!;
        check("bridge: target with no code", nc.NoCode && nc.Code == null, "");
        var fpc = BridgeReport.Parse("{\"t\":1,\"k\":\"FlightPlan\",\"ac\":\"AAL123\",\"cid\":\"4A2\",\"code\":4521}")!;
        eq("bridge: flight plan assigned code", 4521, fpc.Code);

        var pt = BridgeReport.Parse("{\"t\":1,\"k\":\"EramTrack\",\"ac\":\"FFT1493\",\"po\":[{\"id\":\"p1\",\"ffac\":\"ZNY\",\"fsec\":\"56\",\"tfac\":\"ZNY\",\"tsec\":\"34\"},{\"id\":\"p2\",\"ffac\":\"ZNY\",\"fsec\":\"34\",\"tfac\":\"ZNY\",\"tsec\":\"42\",\"ack\":true}]}")!;
        eq("bridge: pointouts", 2, pt.Pointouts.Count);
        eq("bridge: pointout to", "34", pt.Pointouts[0].ToSec);
        check("bridge: pointout pending", !pt.Pointouts[0].Ack, "");
        check("bridge: pointout acknowledged", pt.Pointouts[1].Ack, "");

        eq("bridge: junk", null, BridgeReport.Parse("not json"));
        eq("bridge: empty", null, BridgeReport.Parse(""));

        eq("bridge alt: feet kept", 4200, BridgeReport.AltitudeFeet(4200, 4300));
        eq("bridge alt: hundreds scaled", 35000, BridgeReport.AltitudeFeet(350, 34980));
        eq("bridge alt: low aircraft in feet", 800, BridgeReport.AltitudeFeet(800, 820));

        // CRC CIDs from the bridge (CRC Companion): flight plans set them, ERAM tracks add the owning sector.
        var t0 = new DateTime(2026, 12, 3, 12, 0, 0, DateTimeKind.Utc);
        var cids = new BridgeCids();
        check("cids: flight plan sets a CID", cids.Apply(BridgeReport.Parse("{\"t\":1,\"k\":\"FlightPlan\",\"id\":\"p1\",\"ac\":\"UAL1183\",\"cid\":\"990\"}")!, t0), "");
        eq("cids: find", "990", cids.Find("ual1183")?.Cid);
        eq("cids: find by CID", "UAL1183", cids.FindByCid("990")?.Callsign);
        check("cids: same CID again is no change", !cids.Apply(BridgeReport.Parse("{\"t\":1,\"k\":\"FlightPlan\",\"ac\":\"UAL1183\",\"cid\":\"990\"}")!, t0), "");
        cids.Apply(BridgeReport.Parse("{\"t\":1,\"k\":\"EramTrack\",\"ac\":\"UAL1183\",\"osec\":\"31\",\"ofac\":\"ZDC\"}")!, t0);
        eq("cids: owning sector from the ERAM track", "31", cids.Find("UAL1183")?.Sector);
        cids.Apply(BridgeReport.Parse("{\"t\":1,\"k\":\"EramTrack\",\"ac\":\"AAL500\",\"osec\":\"32\"}")!, t0);
        cids.Apply(BridgeReport.Parse("{\"t\":1,\"k\":\"FlightPlan\",\"ac\":\"AAL500\",\"cid\":\"026\"}")!, t0);
        eq("cids: sector known before the plan", "32", cids.Find("AAL500")?.Sector);
        cids.Apply(BridgeReport.Parse("{\"t\":1,\"k\":\"FlightPlan\",\"ac\":\"SWA9\",\"cid\":\"990\"}")!, t0);
        eq("cids: a reused CID moves to the new flight", "SWA9", cids.FindByCid("990")?.Callsign);
        eq("cids: the old flight loses it", null, cids.Find("UAL1183"));
        check("cids: a bad CID is ignored", !cids.Apply(BridgeReport.Parse("{\"t\":1,\"k\":\"FlightPlan\",\"ac\":\"DAL1\",\"cid\":\"12\"}")!, t0), "");
        check("cids: other kinds are ignored", !cids.Apply(BridgeReport.Parse("{\"t\":1,\"k\":\"EramTarget\",\"ac\":\"DAL1\",\"code\":1200,\"lat\":1,\"lon\":2}")!, t0), "");
        eq("cids: count", 2, cids.Count);
        cids.Clear();
        eq("cids: cleared when CRC goes", null, cids.Find("AAL500"));

        // QF readouts from CRC's Response Area (bridge protocol 6), as CRC 2.18.3 shows them.
        Func<string, bool> known = w => w == "UAL1183" || w == "N123AB" || w == "DAL1600";
        Func<string, string?> cidOf = w => w == "UAL1183" ? "990" : w == "DAL1600" ? "643" : null;
        const string real = "2104\n643 DAL1600(30) B738/L 2642 459 350 KCVG.SILKS6.TRFWA..WINNA..NOTWO..LUCKK..HONID.Q81.NICKI..PLYER.TYNEE4.KRSW TCAS";
        eq("readout: CRC's QF readout", "DAL1600", BridgeCids.ReadoutCallsign(real, known, cidOf));
        eq("readout: CRC's QF readout, no CIDs known", "DAL1600", BridgeCids.ReadoutCallsign(real, known));
        eq("readout: a mark after the callsign", "APK647", BridgeCids.ReadoutCallsign("0322\n603 APK647*(43) B772/L\n1311 486 340 KORD..DENNT", w => w == "APK647", w => w == "APK647" ? "603" : null));
        eq("readout: a mark, no CIDs known", "APK647", BridgeCids.ReadoutCallsign("0322\n603 APK647*(43) B772/L", w => w == "APK647"));
        eq("readout: no owning sector", "N123AB", BridgeCids.ReadoutCallsign("0812\r\n4A2 n123ab C172/G 1200 110 050 KJYO..", known));
        eq("readout: unknown flight", null, BridgeCids.ReadoutCallsign("2104\n123 DAL9(30) B738/L", known));
        eq("readout: empty", null, BridgeCids.ReadoutCallsign("", known));
        eq("readout: the flight with its CID comes first", "UAL1183", BridgeCids.ReadoutCallsign("N123AB\n990 UAL1183 B738/L", known, cidOf));
        // CIDs handed to the vUSALink app (eramv2-cids.json): the bridge's pairs, plus ERAMv2's for other flights.
        var now = new DateTime(2026, 12, 4, 12, 0, 0, DateTimeKind.Utc);
        var share = new BridgeCids();
        share.Apply(BridgeReport.Parse("{\"t\":1,\"k\":\"EramTrack\",\"ac\":\"DAL1600\",\"osec\":\"30\"}")!, now.AddMinutes(-5));
        share.Apply(BridgeReport.Parse("{\"t\":1,\"k\":\"FlightPlan\",\"ac\":\"DAL1600\",\"cid\":\"643\"}")!, now.AddMinutes(-5));
        int v0 = share.Version;
        share.Apply(BridgeReport.Parse("{\"t\":1,\"k\":\"FlightPlan\",\"ac\":\"APK647\",\"cid\":\"603\"}")!, now);
        check("share: a new CID changes the version", share.Version != v0, "");
        const string eramv2 = "[{\"cid\":\"151\",\"callsign\":\"SKW5646\",\"sector\":\"32\",\"at\":\"2026-12-04T11:00:00.0000000Z\"},"
            + "{\"cid\":\"643\",\"callsign\":\"UAL9\",\"sector\":\"\",\"at\":\"2026-12-04T11:00:00.0000000Z\"},"
            + "{\"cid\":\"777\",\"callsign\":\"AAL1\",\"sector\":\"\",\"at\":\"2026-12-03T20:00:00.0000000Z\"}]";
        var merged = System.Text.Json.JsonDocument.Parse(SharedCidFile.Merge(eramv2, share.All(), now)).RootElement;
        string Pair(System.Text.Json.JsonElement e) => e.GetProperty("cid").GetString() + "=" + e.GetProperty("callsign").GetString() + "(" + e.GetProperty("sector").GetString() + ")";
        var pairs = new System.Collections.Generic.List<string>();
        foreach (var e in merged.EnumerateArray()) pairs.Add(Pair(e));
        eq("share: bridge pairs, then ERAMv2's other flights", "603=APK647() 643=DAL1600(30) 151=SKW5646(32)", string.Join(" ", pairs));
        eq("share: the bridge's time is kept", now.AddMinutes(-5),
            DateTime.Parse(merged[1].GetProperty("at").GetString()!, null, System.Globalization.DateTimeStyles.RoundtripKind).ToUniversalTime());
        eq("share: empty file", 2, System.Text.Json.JsonDocument.Parse(SharedCidFile.Merge(null, share.All(), now)).RootElement.GetArrayLength());
        eq("share: junk file", 2, System.Text.Json.JsonDocument.Parse(SharedCidFile.Merge("{oops", share.All(), now)).RootElement.GetArrayLength());
        eq("share: nothing from the bridge keeps ERAMv2's", 2, System.Text.Json.JsonDocument.Parse(SharedCidFile.Merge(eramv2, new BridgeCids().All(), now)).RootElement.GetArrayLength());

        var ra = BridgeReport.Parse("{\"t\":1,\"k\":\"ra\",\"txt\":\"1534 UAL1183 990\"}")!;
        eq("readout: bridge line text", "1534 UAL1183 990", ra.Text);
    }
}
