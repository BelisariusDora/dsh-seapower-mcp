"""Run the bridge's actual /tracks side projection against a plot-only Vehicle stub."""
import os
import pathlib
import subprocess
import tempfile
import unittest


ROOT = pathlib.Path(__file__).resolve().parents[1]
CSC = pathlib.Path(os.environ.get("WINDIR", "C:/Windows")) / "Microsoft.NET/Framework64/v4.0.30319/csc.exe"


class TrackSideTests(unittest.TestCase):
    def test_track_serializer_uses_observed_side(self):
        api = (ROOT / "src/Api.cs").read_text(encoding="utf-8")
        track = api.split("private static void AddTrack(", 1)[1].split("items.Add(t);", 1)[0]
        self.assertIn('bool identified = Truthy(Member(v, "Identified"));', track)
        self.assertIn('t["side"] = ObservedTrackSide(v, identified);', track)
        self.assertIn('t["identified"] = identified;', track)

    @unittest.skipUnless(CSC.is_file(), "requires the bridge's .NET Framework compiler")
    def test_observed_relationships(self):
        api = (ROOT / "src/Api.cs").read_text(encoding="utf-8")
        start = api.index("private static string ObservedTrackSide(")
        end = api.index("private static void AddTrack(", start)
        # Exclude the underlying object and true relationship from the stub's API.
        harness = """
using System;
enum RelationsState { Unknown, Hostile, Neutral, Friendly }
class Taskforce { public string Side = "Enemy"; }
class Globals { public static Taskforce _playerTaskforce = new Taskforce(); }
class Vehicle {
    public class Plot { public Taskforce Value; }
    public Plot UnitTaskforce = new Plot();
    public RelationsState Relation;
    public bool Read;
    public bool Fail;
    public RelationsState CurrentRelationship() {
        Read = true;
        if (Fail) throw new InvalidOperationException();
        return Relation;
    }
}
class Test {
    """ + api[start:end] + """
    static void Expect(string expected, string actual) {
        if (actual != expected) throw new Exception(expected + " != " + actual);
    }
    static void Main() {
        Vehicle v = new Vehicle { Relation = RelationsState.Friendly };
        v.UnitTaskforce.Value = new Taskforce(); // UK06 allied force with Enemy TfType
        Expect("Unknown", ObservedTrackSide(v, false));
        if (v.Read) throw new Exception("Queried an unidentified contact");
        Expect("Friendly", ObservedTrackSide(v, true));
        v.UnitTaskforce.Value = Globals._playerTaskforce;
        Expect("Player", ObservedTrackSide(v, true));
        v.UnitTaskforce.Value = null; // forced plot relationship
        Expect("Friendly", ObservedTrackSide(v, true));
        v.Relation = RelationsState.Neutral;
        Expect("Neutral", ObservedTrackSide(v, true));
        v.Relation = RelationsState.Hostile;
        Expect("Enemy", ObservedTrackSide(v, true));
        v.Fail = true;
        Expect("Unknown", ObservedTrackSide(v, true));
        v.Fail = false;
        v.Relation = RelationsState.Unknown;
        Expect("Unknown", ObservedTrackSide(v, true));
    }
}
"""
        with tempfile.TemporaryDirectory() as temp:
            path = pathlib.Path(temp) / "test.cs"
            path.write_text(harness, encoding="utf-8")
            subprocess.run([CSC, "/nologo", "/langversion:5", path], cwd=temp, check=True)
            subprocess.run([path.with_suffix(".exe")], cwd=temp, check=True)


if __name__ == "__main__":
    unittest.main()
