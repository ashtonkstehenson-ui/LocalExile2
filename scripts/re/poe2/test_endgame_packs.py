"""Check map pack indexing with synthetic tables only."""
from pathlib import Path
import sys
import unittest
from unittest.mock import patch

sys.path.insert(0, str(Path(__file__).resolve().parent))
import monster_varieties as monsters  # noqa: E402


class EndgamePackTests(unittest.TestCase):
    def setUp(self):
        def pack(name, areas, weights):
            return dict(Id=name, WorldAreas=areas, _8=weights, MinCount=1, MaxCount=3, _18=True,
                        BossMonsters=[], AdditionalMonsters=[])

        self.tables = {
            "WorldAreas": [dict(Id="Hub", IsTown=True, Topologies=[0]),
                           dict(Id="A", IsTown=False, Topologies=[0]),
                           dict(Id="B", IsTown=False, Topologies=[0]),
                           dict(Id="C", IsTown=False, Topologies=[])],
            "EndgameMaps": [dict(WorldArea=0, MonsterPacks=[0]), dict(WorldArea=1, MonsterPacks=[0, 1, 1]),
                            dict(WorldArea=2, MonsterPacks=[]), dict(WorldArea=3, MonsterPacks=[0]),
                            dict(WorldArea=None, MonsterPacks=[0]), dict(WorldArea=9, MonsterPacks=[1]),
                            dict(WorldArea=1, MonsterPacks=[None, -1, 8])],
            "MonsterPacks": [pack("forward", [0], [7]), pack("both", [2, 1], [8, 4]),
                             pack("reverse", [2], [])],
            "MonsterVarieties": [dict(Id="Example")],
            "MonsterPackEntries": [dict(MonsterPacksKey=i, MonsterVarietiesKey=0, Weight=1) for i in range(3)]
        }
        context = patch.object(monsters.dat, "table", side_effect=self.tables.__getitem__)
        context.start()
        self.addCleanup(context.stop)

    def test_direct_and_reverse_links_are_combined_once_without_changing_campaign_lookup(self):
        links = monsters.endgame_pack_links()
        self.assertEqual(links, {"A": {0, 1}, "B": set()})
        rows = monsters.packs(links, links)
        self.assertEqual([(p["id"], p["weight"]) for p in rows["A"]], [("forward", 7), ("both", 4)])
        self.assertEqual([(p["id"], p["weight"]) for p in rows["B"]], [("both", 8), ("reverse", 1)])
        self.assertEqual([p["id"] for p in monsters.packs(["A"])["A"]], ["both"])

    def test_an_unrelated_per_area_weight_cannot_be_used_for_a_forward_link(self):
        self.tables["MonsterPacks"][0].update(WorldAreas=[0, 2], _8=[15, 25])
        links = monsters.endgame_pack_links()
        self.assertEqual([p["id"] for p in monsters.packs(links, links)["A"]], ["both"])


if __name__ == "__main__":
    unittest.main()
