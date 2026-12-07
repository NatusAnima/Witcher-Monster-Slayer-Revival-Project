import collections
import json
import math
import os
from pathlib import Path
import random
from concurrent.futures import ThreadPoolExecutor
import tempfile
import threading
import time
from unittest.mock import patch
import unittest

import placement_policy
import playable_locations as pl
import s2cells


class S2CellTests(unittest.TestCase):
    def test_face_cells_and_round_trips(self):
        self.assertEqual(s2cells.from_face_ij(0, 0, 0, 0), 0x1000000000000000)
        rng = random.Random(7)
        for _ in range(500):
            lat, lng = rng.uniform(-85, 85), rng.uniform(-180, 180)
            cell = s2cells.cell_of(lat, lng, 14)
            self.assertEqual(s2cells.level(cell), 14)
            self.assertEqual(s2cells.cell_of(*s2cells.center(cell), 14), cell)
            leaf = s2cells.cell_of(lat, lng, 30)
            self.assertEqual((leaf & -(1 << 32)) | (1 << 32), cell)

    def test_rejects_non_cells(self):
        for bad in (0, 1 << 64, 0xF000000000000000, 0x1000000000000002):
            with self.assertRaises(ValueError):
                s2cells.level(bad)

    def test_neighbor_relation_is_symmetric_at_face_edges_and_corners(self):
        size = 1 << pl.CELL_LEVEL
        positions = (0, 1, size // 2, size - 2, size - 1)
        shift = s2cells.MAX_LEVEL - pl.CELL_LEVEL
        for face in range(6):
            for i in positions:
                for j in positions:
                    cell = s2cells.from_face_ij(face, i << shift, j << shift, pl.CELL_LEVEL)
                    neighbors = s2cells.neighbors(cell)
                    self.assertIn(len(neighbors), (7, 8))
                    for other in neighbors:
                        self.assertIn(cell, s2cells.neighbors(other))


class CandidateTests(unittest.TestCase):
    """A synthetic cell: a street across the middle, a footway beside it and one further away,
    a building, a pond and a wood. Coordinates are fictional."""

    def setUp(self):
        self.cell = s2cells.cell_of(10.0, 20.0, 14)
        self.proj = pl.Projection(*s2cells.center(self.cell))

    def way(self, highway, points, **tags):
        return {"type": "way", "tags": dict(highway=highway, **tags),
                "geometry": [dict(zip(("lat", "lon"), self.proj.latlng(x, y))) for x, y in points]}

    def area(self, kind, x0, y0, x1, y1):
        ring = [self.proj.latlng(x, y) for x, y in ((x0, y0), (x1, y0), (x1, y1), (x0, y1))]
        return {"type": "area", "kind": kind, "rings": [ring]}

    def points(self, *elements):
        return [(p, self.proj.xy(p["lat"], p["lng"])) for p in pl.candidates({"elements": list(elements)}, self.cell)]

    def test_points_keep_clear_of_streets_buildings_and_water(self):
        found = self.points(
            self.way("residential", [(-300, 0), (300, 0)]),
            self.way("footway", [(-300, 8), (300, 8)]),            # sidewalk-like, too close to the street
            self.way("footway", [(-300, 120), (300, 120)]),
            self.way("path", [(-300, -150), (300, -150)], access="private"),
            self.area("building", -50, 110, 50, 130),
            self.area("water", 150, 100, 250, 140))
        self.assertTrue(found)
        for point, (x, y) in found:
            self.assertGreater(abs(y), pl.CARRIAGEWAY_CLEARANCE_M)
            self.assertFalse(-50 - pl.BUILDING_CLEARANCE_M <= x <= 50 + pl.BUILDING_CLEARANCE_M
                             and 110 - pl.BUILDING_CLEARANCE_M <= y <= 130 + pl.BUILDING_CLEARANCE_M)
            self.assertFalse(150 <= x <= 250 and 100 <= y <= 140)
            self.assertNotAlmostEqual(y, -150, delta=1)            # private path
        near_water = [p for p, (x, y) in found if x > 100]
        self.assertTrue(near_water and all(pl.WATER in p["biomes"] for p in near_water))
        self.assertTrue(all(pl.URBAN in p["biomes"] for p, (x, y) in found if abs(x) < 100))

    def test_places_stand_off_the_path(self):
        # Tuning places.offPath: beside a footpath by the distance, every other one half as far again; 0 keeps them on it.
        path = self.way("footway", [(-300, 0), (300, 0)])
        found = pl.candidates({"elements": [path]}, self.cell, off_path=12)
        offsets = sorted({round(abs(y)) for _, y in (self.proj.xy(p["lat"], p["lng"]) for p in found)})
        self.assertEqual(offsets, [12, 18])
        on_path = pl.candidates({"elements": [path]}, self.cell, off_path=0)
        self.assertTrue(on_path and all(abs(self.proj.xy(p["lat"], p["lng"])[1]) < 1 for p in on_path))

    def test_main_roads_keep_a_wider_clearance(self):
        found = self.points(self.way("primary", [(-300, 0), (300, 0)]),
                            self.way("footway", [(-300, 25), (300, 25)]),
                            self.way("footway", [(-300, 40), (300, 40)]))
        self.assertTrue(found)
        self.assertTrue(all(y > pl.MAJOR_ROAD_CLEARANCE_M for _, (_, y) in found))

    def test_woods_give_forest_points_and_sampling_is_spaced_and_varies(self):
        found = pl.candidates({"elements": [self.area("forest", -300, -300, 300, 300)]}, self.cell)
        self.assertTrue(found and all(p["biomes"] == [pl.FOREST] and p["kind"] == "forest" for p in found))
        first, second = pl.sample(found, self.cell, 0), pl.sample(found, self.cell, 1)
        self.assertEqual(len(first), pl.MAX_PER_CELL)  # a cell of nothing but wood: the other grounds' shares go to it
        xy = [self.proj.xy(p["lat"], p["lng"]) for p in first]
        self.assertTrue(all(math.dist(a, b) >= pl.MIN_SPACING_M for i, a in enumerate(xy) for b in xy[i + 1:]))
        self.assertNotEqual({(p["lat"], p["lng"]) for p in first}, {(p["lat"], p["lng"]) for p in second})
        self.assertEqual(first, pl.sample(found, self.cell, 0))

    def test_a_big_wood_does_not_crowd_out_the_paths_and_parks_beside_it(self):
        # A wood over most of the cell is a grid of hundreds of points; a park and a footway give far fewer. Drawn evenly from
        # all of them, the wood took two thirds of the places and the paths around it were left nearly empty. The place mix
        # gives each ground its share instead (paths 40, parks 25, woods 15 by default); a ground that runs out of points at
        # the spacing (one footway across the cell holds about seven) leaves the rest of its share to the others.
        found = pl.candidates({"elements": [
            self.area("forest", -300, -300, 300, 100), self.area("park", -300, 150, 300, 300),
            self.way("footway", [(-300, 125), (300, 125)])]}, self.cell)
        grounds = lambda points: collections.Counter(p["ground"] for p in points)
        self.assertGreater(grounds(found)["woods"], len(found) / 2)  # the wood is most of the points
        for epoch in range(5):
            places = pl.sample(found, self.cell, epoch)
            mix = grounds(places)
            self.assertEqual(len(places), pl.MAX_PER_CELL)
            self.assertLess(mix["woods"], mix["parks"])   # 15 against 25
            self.assertGreaterEqual(mix["paths"], 6)       # every place the footway can hold
            self.assertTrue(all(p["id"].startswith(f"lab-{self.cell:016x}-{epoch}-{pl.PLACEMENT_VERSION}") for p in places))
        # the player's numbers: no woods, nothing but woods, more and closer places
        tuning = lambda **values: dict(pl.Tuning.defaults(), **{"places." + k: v for k, v in values.items()})
        self.assertEqual(grounds(pl.sample(found, self.cell, 0, tuning=tuning(woods=0)))["woods"], 0)
        self.assertEqual(set(grounds(pl.sample(found, self.cell, 0, tuning=tuning(paths=0, parks=0)))), {"woods"})
        dense = pl.sample(found, self.cell, 0, tuning=tuning(perCell=40, spacing=30))
        xy = [self.proj.xy(p["lat"], p["lng"]) for p in dense]
        self.assertEqual(len(dense), 40)
        self.assertTrue(all(math.dist(a, b) >= 30 for i, a in enumerate(xy) for b in xy[i + 1:]))

    def test_quiet_streets_get_places_beside_them_when_the_clearance_allows(self):
        # Towns often map only their streets, and the maintainer wants monsters on them (2026-10-09): the default draw's
        # clearance is below STREET_SIDE_M. At a scheduled policy's 20 m nothing lies near a street; below STREET_SIDE_M both
        # sides of a residential street get points, still clear of buildings, and a main road keeps its own clearance.
        self.assertLess(pl.Tuning.defaults()["places.streetClearance"], pl.STREET_SIDE_M)
        street, house = self.way("residential", [(-300, 0), (300, 0)]), self.area("building", -50, 10, 50, 40)
        self.assertEqual(self.points(street, house), [])
        found = [(p, *self.proj.xy(p["lat"], p["lng"]))
                 for p in pl.candidates({"elements": [street, house]}, self.cell, clearance=12)]
        self.assertTrue(found)
        self.assertTrue(all(p["kind"] == "street" and abs(abs(y) - pl.STREET_SIDE_M) < 0.5 for p, x, y in found))
        self.assertEqual({y > 0 for _, _, y in found}, {True, False})
        self.assertFalse(any(abs(x) <= 50 + pl.BUILDING_CLEARANCE_M and y > 0 for _, x, y in found))
        self.assertEqual(pl.candidates({"elements": [self.way("primary", [(-300, 0), (300, 0)])]}, self.cell, clearance=10), [])
        # a bigger street gets them only where houses stand (a country road often has no pavement)
        road = self.way("tertiary", [(-300, -150), (300, -150)])
        self.assertEqual(pl.candidates({"elements": [road]}, self.cell, clearance=12), [])
        housed = [self.proj.xy(p["lat"], p["lng"]) for p in
                  pl.candidates({"elements": [road, self.area("building", -20, -200, 20, -180)]}, self.cell, clearance=12)]
        self.assertTrue(housed)
        self.assertTrue(all(abs(x) <= 20 + pl.URBAN_NEAR_M and abs(abs(y + 150) - pl.STREET_SIDE_M) < 0.5 for x, y in housed))

    def test_path_offsets_stay_in_open_ground_and_avoid_obstacles(self):
        path = self.way('path', [(-180, 0), (180, 0)])
        plain = self.points(path)
        self.assertTrue(plain)
        self.assertTrue(all(abs(y) < 0.2 for _, (_, y) in plain))
        found = self.points(path, self.area('park', -190, -20, 190, 20),
                            self.area('water', -50, 3, 50, 20))
        offset = [(p, x, y) for p, (x, y) in found if p['kind'] == 'path']
        self.assertTrue(offset)
        self.assertTrue(all(5.8 <= abs(y) <= 9.2 for _, x, y in offset))
        self.assertTrue(all(y < 0 for _, x, y in offset if abs(x) < 50))
        self.assertTrue(all(-190 <= x <= 190 and abs(y) < 20 for _, x, y in offset))

    def test_close_nemeta_across_boundary_have_one_winner_for_every_request_subset(self):
        face, i, j, level = s2cells.to_face_ij(self.cell)
        shift = s2cells.MAX_LEVEL - level
        other = s2cells.from_face_ij(face, (i + 1) << shift, j << shift, level)
        corners = s2cells.corners(self.cell)
        lat, lng = ((a + b) / 2 for a, b in zip(corners[1], corners[2]))
        anchor = pl.Projection(lat, lng)
        points = {}
        for cell in (self.cell, other):
            x, y = anchor.xy(*s2cells.center(cell)); scale = 2 / math.hypot(x, y)
            a, b = anchor.latlng(x * scale, y * scale)
            points[cell] = dict(id=f'synthetic-{cell}', lat=a, lng=b, biomes=[pl.GRASSLAND], kind='path')
        service = pl.PlayableLocations(None)
        service.cell = service.points = lambda cell, epoch: [points[cell]] if cell in points else []
        self.assertLess(pl._distance_m(*points.values()), 5)
        for epoch in range(12):
            together = service.payload([self.cell, other], epoch)
            self.assertEqual(together, service.payload([other, self.cell], epoch))
            self.assertEqual(together, {**service.payload([self.cell], epoch), **service.payload([other], epoch)})
            self.assertEqual(sum(v['nest_place_id'] is not None for v in together.values()), 1)


class WalkingTests(unittest.TestCase):
    # Around (0, 0) a degree is ~111 km, so 0.0009° is ~100 m.
    @staticmethod
    def road(n, klass, *points):
        return (n, klass, tuple(round(v * 1e7) for p in points for v in p))

    def test_walking_follows_the_paths_not_the_crow(self):
        # A U: the target is 100 m east of the player but the path goes 900 m north, east and back.
        u = self.road(1, "footway", (0, 0), (0.0081, 0), (0.0081, 0.0009), (0, 0.0009))
        metres = pl.walking_metres([u], (0, 0), [(0, 0.0009)], 5000)[0]
        self.assertTrue(1880 < metres < 1920, metres)
        self.assertEqual(pl.walking_metres([u], (0, 0), [(0, 0.0009)], 1500), [None])   # past the limit

    def test_unconnected_paths_and_motorways_do_not_walk(self):
        west = self.road(1, "path", (0, 0), (0.0045, 0))
        east = self.road(2, "path", (0, 0.0045), (0.0045, 0.0045))           # across a river 500 m away: no bridge
        motorway = self.road(3, "motorway", (0.0045, 0), (0.0045, 0.0045))   # the only link, but nobody walks there
        self.assertEqual(pl.walking_metres([west, east, motorway], (0, 0), [(0.0045, 0.0045), (0.0045, 0)], 5000)[0], None)
        self.assertTrue(495 < pl.walking_metres([west, east], (0, 0), [(0.0045, 0)], 5000)[0] < 505)

    def test_a_loose_end_beside_a_street_joins_it_and_places_snap_on(self):
        street = self.road(1, "residential", (0, -0.0045), (0, 0.0045))
        footway = self.road(2, "footway", (0.0001, 0.001), (0.0045, 0.001))   # ends ~11 m short of the street (its pavement)
        metres = pl.walking_metres([street, footway], (0, 0), [(0.0045, 0.0012), (0, 0.003)], 5000)
        self.assertTrue(600 < metres[0] < 640, metres)       # 111 m along the street, 11 m across, 489 m up, 22 m off the path
        self.assertTrue(330 < metres[1] < 337, metres)       # the same street: straight along it
        self.assertEqual(pl.walking_metres([street], (0.01, 0), [(0, 0.003)], 5000), [None])   # the player 1 km from any path


class TuningTests(unittest.TestCase):
    """The place settings come from the dashboard's file, looked at about once a second."""

    def setUp(self):
        self.directory = tempfile.TemporaryDirectory()
        self.addCleanup(self.directory.cleanup)
        self.path = Path(self.directory.name) / "tuning.json"

    def values(self, tuning):
        tuning._checked = 0  # skip the one-second pause between looks
        return tuning.values()

    def save(self, text):
        self.path.write_text(text)
        os.utime(self.path, ns=(time.time_ns() + self.path.stat().st_size, time.time_ns() + self.path.stat().st_size))

    def test_missing_damaged_and_impossible_values_mean_the_default_or_the_last_good_one(self):
        tuning, defaults = pl.Tuning(self.path), pl.Tuning.defaults()
        self.assertEqual(self.values(tuning), defaults)                                     # no file yet
        self.save(json.dumps({"schemaVersion": 1, "values": {"places.woods": 5, "places.perCell": 30}}))
        self.assertEqual(self.values(tuning), dict(defaults, **{"places.woods": 5, "places.perCell": 30}))
        self.save('{"schemaVersion": 1, "values": {"places.')                              # half written: the last good values stay
        self.assertEqual(self.values(tuning)["places.woods"], 5)
        self.save(json.dumps({"schemaVersion": 1, "values": {"places.woods": 101, "places.spacing": True, "places.perCell": 30}}))
        self.assertEqual(self.values(tuning), dict(defaults, **{"places.perCell": 30}))     # impossible: that one's default
        self.path.unlink()                                                                 # removed: back to the defaults
        self.assertEqual(self.values(tuning), defaults)
        self.assertEqual(pl.Tuning(None).values(), defaults)

    def test_the_places_follow_the_file_without_a_restart(self):
        cell = s2cells.cell_of(10, 20, pl.CELL_LEVEL)
        proj = pl.Projection(*s2cells.center(cell))
        wood = [proj.latlng(x, y) for x, y in [(-300, -300), (300, -300), (300, 130), (-300, 130)]]
        park = [proj.latlng(x, y) for x, y in [(-300, 160), (300, 160), (300, 300), (-300, 300)]]

        class Index:
            def covers(self, *args): return True
            def document(self, *args, clip=None):
                return {"elements": [dict(type="area", kind="forest", rings=[wood]), dict(type="area", kind="park", rings=[park])]}

        service = pl.PlayableLocations(Index(), None, self.path)
        count = lambda: sum(p["ground"] == "woods" for p in service.cell(cell, 123))
        self.assertTrue(0 < count() < pl.MAX_PER_CELL)  # woods and parks both (the park fills up at the spacing first)
        for woods, parks, expected in ((0, 25, 0), (15, 0, pl.MAX_PER_CELL)):
            self.save(json.dumps({"schemaVersion": 1, "values": {"places.woods": woods, "places.parks": parks}}))
            service.tuning._checked = 0
            self.assertEqual(count(), expected)

    def test_a_nemeton_keeps_its_spot_every_day_and_whatever_the_place_mix(self):
        cell = s2cells.cell_of(10, 20, pl.CELL_LEVEL)
        proj = pl.Projection(*s2cells.center(cell))
        wood = [proj.latlng(x, y) for x, y in [(-250, -250), (250, -250), (250, 100), (-250, 100)]]
        park = [proj.latlng(x, y) for x, y in [(-250, 150), (250, 150), (250, 280), (-250, 280)]]

        class Index:
            def covers(self, *args): return True
            def document(self, *args, clip=None):
                return {"elements": [dict(type="area", kind="forest", rings=[wood]), dict(type="area", kind="park", rings=[park])]}

        service = pl.PlayableLocations(Index(), None, self.path)
        def nest(epoch):
            row = service.payload([cell], epoch)[str(cell)]
            spot, = [p for p in row["places"] if p["id"] == row["nest_place_id"]]
            # the game shows it only on a place of the reply; the day's places keep the spacing from it
            self.assertEqual(spot["id"], f"lab-{cell:016x}-{epoch}-{pl.PLACEMENT_VERSION * 1000 + 999}")
            self.assertTrue(all(pl._distance_m(p, spot) >= pl.MIN_SPACING_M for p in row["places"] if p is not spot))
            return spot["lat"], spot["lng"]
        spot = nest(123)
        self.assertEqual(nest(124), spot)
        self.save(json.dumps({"schemaVersion": 1, "values": {"places.woods": 0, "places.parks": 25}}))
        service.tuning._checked = 0
        self.assertEqual(nest(125), spot)


class CacheTests(unittest.TestCase):
    def test_lru_and_point_budget_bound_memory_without_changing_results(self):
        memo = pl._BoundedMemo(entries=2, points=5)
        calls = []
        def get(key, count):
            return memo.get(key, lambda: calls.append(key) or [key] * count)
        self.assertEqual(get('a', 2), ['a'] * 2)
        get('b', 2); get('a', 2); get('c', 2)  # b is least recently used.
        self.assertEqual(calls, ['a', 'b', 'c'])
        self.assertEqual(memo.stats()['entries'], 2)
        get('b', 4)  # The point budget, not just the entry budget, evicts both older rows.
        self.assertEqual((memo.stats()['entries'], memo.stats()['points']), (1, 4))
        get('oversized', 6); get('oversized', 6)
        self.assertEqual(calls.count('oversized'), 2)
        self.assertLessEqual(memo.stats()['points'], 5)

    def test_simultaneous_misses_compute_once_and_failures_retry(self):
        memo = pl._BoundedMemo(entries=4, points=100)
        started, release = threading.Event(), threading.Event()
        calls = []
        def compute():
            calls.append(1); started.set()
            if not release.wait(3): raise TimeoutError('synthetic gate')
            return ['same']
        with ThreadPoolExecutor(max_workers=8) as executor:
            futures = [executor.submit(memo.get, 'one', compute) for _ in range(8)]
            self.assertTrue(started.wait(3)); release.set()
            self.assertEqual([f.result(3) for f in futures], [['same']] * 8)
        self.assertEqual(len(calls), 1)
        with self.assertRaises(ValueError):
            memo.get('bad', lambda: (_ for _ in ()).throw(ValueError('synthetic')))
        self.assertEqual(memo.get('bad', lambda: ['recovered']), ['recovered'])
        self.assertEqual(memo.stats()['inflight'], 0)

    def test_sample_cache_separates_epochs_and_reproduces_after_eviction(self):
        cell = s2cells.cell_of(10, 20, pl.CELL_LEVEL)
        proj = pl.Projection(*s2cells.center(cell))
        ring = [proj.latlng(x, y) for x, y in [(-200, -200), (200, -200), (200, 200), (-200, 200)]]
        class Index:
            calls = 0
            def covers(self, *args): return True
            def document(self, *args, clip=None):
                self.calls += 1
                return {'elements': [dict(type='area', kind='forest', rings=[ring])]}
        index = Index(); service = pl.PlayableLocations(index)
        service._sampled = pl._BoundedMemo(entries=2, points=2 * pl.MAX_PER_CELL)
        with patch.object(pl, 'sample', wraps=pl.sample) as sample:
            original = service.cell(cell, 123)
            self.assertEqual(original, service.cell(cell, 123))
            service.cell(cell, 124); service.cell(cell, 125)
            self.assertEqual(original, service.cell(cell, 123))
            self.assertEqual(sample.call_count, 4)
        self.assertEqual(index.calls, 1)
        self.assertTrue(all(f'-123-' in row['id'] for row in original))
        self.assertEqual(service._sampled.stats()['entries'], 2)


class NemetonSpotTests(unittest.TestCase):
    """A nemeton's spot is decided once per cell and survives what would draw it elsewhere; the dashboard can overrule it."""

    def setUp(self):
        self.directory = tempfile.TemporaryDirectory()
        self.addCleanup(self.directory.cleanup)
        folder = Path(self.directory.name)
        self.spots, self.pins, self.tuning, self.policy = (folder / name for name in
            ("nemeton-spots.json", "nemeton-pins.json", "tuning.json", "placement-policy.json"))
        self.cell = s2cells.cell_of(10, 20, pl.CELL_LEVEL)
        self.proj = pl.Projection(*s2cells.center(self.cell))
        self.elements = self.town()
        owner = self

        class Index:
            meta = {}
            covered = True
            def covers(self, *args): return self.covered
            def document(self, *args, clip=None): return {"elements": list(owner.elements)}
        self.index = Index()

    def town(self):
        rows = []
        for y in range(-900, 901, 50):   # over this cell and its neighbours
            rows.append({"type": "way", "tags": {"highway": "footway"}, "geometry":
                         [dict(zip(("lat", "lon"), self.proj.latlng(x, y))) for x, y in ((-900, y), (900, y + 7))]})
        return rows

    def service(self, **paths):
        """A fresh service, as after a restart."""
        return pl.PlayableLocations(self.index, self.policy, self.tuning, self.spots, self.pins, **paths)

    def nest(self, service, cell=None, epoch=20761):
        cell = cell or self.cell
        row = service.payload([cell], epoch)[str(cell)]
        if row["nest_place_id"] is None:
            return None
        spot, = [p for p in row["places"] if p["id"] == row["nest_place_id"]]
        return spot["lat"], spot["lng"]

    def write_pins(self, pins=(), removed=()):
        self.pins.write_text(json.dumps(dict(schemaVersion=1, pins=list(pins), removed=[str(c) for c in removed])))

    def test_saved_spot_survives_restarts_settings_policy_and_a_changed_map(self):
        spot = self.nest(self.service())
        self.assertIsNotNone(spot)
        self.assertEqual(self.nest(self.service(), epoch=20800), spot)
        self.tuning.write_text(json.dumps({"schemaVersion": 1, "values": {"places.offPath": 25, "places.streetClearance": 20}}))
        self.assertEqual(self.nest(self.service()), spot)
        self.policy.write_text(json.dumps({"schemaVersion": 1, "versions": [
            {"fromEpoch": 20700, "policy": dict(placement_policy.DEFAULT)}]}))
        self.assertEqual(self.nest(self.service()), spot)
        self.elements = self.elements[:1]   # the mapped paths change: the candidates are others now
        self.assertEqual(self.nest(self.service()), spot)
        self.index.covered = False          # even with its map area gone
        self.assertEqual(self.nest(self.service()), spot)

    def test_without_a_saved_spot_the_settings_would_have_moved_it(self):
        # What the file protects from: the same cell, drawn afresh under other numbers.
        before = self.nest(pl.PlayableLocations(self.index, None, self.tuning))
        self.tuning.write_text(json.dumps({"schemaVersion": 1, "values": {"places.offPath": 25}}))
        self.assertNotEqual(self.nest(pl.PlayableLocations(self.index, None, self.tuning)), before)

    def test_first_save_keeps_the_draw_and_a_cell_without_a_map_stays_undecided(self):
        drawn = self.nest(pl.PlayableLocations(self.index))
        self.assertEqual(self.nest(self.service()), drawn)
        cell = s2cells.neighbors(self.cell)[0]
        self.index.covered = False
        service = self.service()
        self.assertIsNone(self.nest(service, cell))
        self.assertEqual(service.spots.get(cell), (False, None))
        self.index.covered = True
        self.assertIsNotNone(self.nest(self.service(), cell))

    def test_a_cell_decided_without_a_nemeton_stays_without_one_in_any_request_order(self):
        other = s2cells.neighbors(self.cell)[0]
        first = {str(cell): self.nest(self.service(), cell) for cell in (self.cell, other)}
        self.spots.unlink()
        second = {str(cell): self.nest(self.service(), cell) for cell in (other, self.cell)}
        self.assertEqual(first, second)
        self.assertEqual(json.loads(self.spots.read_text())["schemaVersion"], 1)
        self.assertEqual(self.nest(self.service(), self.cell), first[str(self.cell)])

    def test_pin_stands_at_exact_coordinates_and_replaces_the_saved_spot(self):
        service = self.service()
        spot = self.nest(service)
        lat, lng = self.proj.latlng(33, -71)
        lat, lng = round(lat, 6), round(lng, 6)
        self.write_pins([dict(id="pin-1", lat=lat, lng=lng)])
        self.assertEqual(self.nest(service), (lat, lng))     # the file is read again without a restart
        row = service.payload([self.cell], 20761)[str(self.cell)]
        place, = [p for p in row["places"] if p["id"] == row["nest_place_id"]]
        self.assertEqual(place["kind"], "pinned")
        self.assertEqual(place["id"], f"lab-{self.cell:016x}-20761-{pl.PLACEMENT_VERSION * 1000 + 999}")
        self.assertEqual(self.nest(self.service(), epoch=20900), (lat, lng))
        self.assertTrue(all(pl._distance_m(p, place) >= pl.MIN_SPACING_M for p in row["places"] if p is not place))
        self.write_pins()
        self.assertEqual(self.nest(service), spot)           # unpinned: back to its own spot

    def test_pin_stands_outside_the_map_areas_and_on_unsafe_ground(self):
        lat, lng = self.proj.latlng(10, 10)
        self.elements.append({"type": "area", "kind": "building", "rings": [
            [self.proj.latlng(x, y) for x, y in ((0, 0), (20, 0), (20, 20), (0, 20))]]})
        self.write_pins([dict(id="pin-1", lat=lat, lng=lng)])
        service = self.service()
        self.assertEqual(self.nest(service), (round(lat, 6), round(lng, 6)))
        self.index.covered = False
        self.assertEqual(self.nest(self.service()), (round(lat, 6), round(lng, 6)))
        self.assertEqual(self.service().payload([self.cell], 20761)[str(self.cell)]["places"][0]["biomes"], [pl.GRASSLAND])

    def test_removed_cell_has_no_nemeton_until_restored(self):
        service = self.service()
        spot = self.nest(service)
        self.write_pins(removed=[self.cell])
        self.assertIsNone(self.nest(service))
        self.assertIsNone(self.nest(self.service()))
        self.write_pins()
        self.assertEqual(self.nest(service), spot)

    def test_an_undecided_neighbour_gives_way_to_a_pin_only_while_it_stands(self):
        # A neighbour with a nemeton of its own, whose spot this cell's edge can reach within the nest spacing.
        drawn, centre = pl.PlayableLocations(self.index), s2cells.center(self.cell)
        reach = []
        for other in s2cells.neighbors(self.cell):
            spot = drawn.nest_place(other, 20761)
            for corner in s2cells.corners(self.cell) if spot else ():
                lat, lng = corner[0] * .95 + centre[0] * .05, corner[1] * .95 + centre[1] * .05
                if pl._distance_m(spot, dict(lat=lat, lng=lng)) < pl.NEST_SPACING_M:
                    reach.append((other, lat, lng))
        other, lat, lng = reach[0]
        self.assertEqual(s2cells.cell_of(lat, lng, pl.CELL_LEVEL), self.cell)
        service = self.service()
        self.write_pins([dict(id="pin-1", lat=lat, lng=lng)])
        self.assertIsNone(self.nest(service, other))
        self.assertEqual(service.spots.get(other), (False, None))
        self.write_pins()
        self.assertIsNotNone(self.nest(service, other))

    def test_an_exclusion_moves_a_saved_spot_but_not_a_pin(self):
        lat, lng = self.nest(self.service())
        self.policy.write_text(json.dumps({"schemaVersion": 1, "versions": [{"fromEpoch": 20700, "policy": dict(
            placement_policy.DEFAULT, exclusions=[dict(id="keep-out", lat=lat, lng=lng, radiusMeters=20)])}]}))
        moved = self.nest(self.service())
        self.assertNotEqual(moved, (lat, lng))
        self.assertGreater(pl._distance_m(dict(lat=lat, lng=lng), dict(lat=moved[0], lng=moved[1])), 20)
        self.assertEqual(self.nest(self.service()), moved)
        self.write_pins([dict(id="pin-1", lat=lat, lng=lng)])
        self.assertEqual(self.nest(self.service()), (lat, lng))

    def test_damaged_files_do_not_stop_the_service(self):
        service = self.service()
        lat, lng = self.proj.latlng(5, 5)
        self.write_pins([dict(id="pin-1", lat=lat, lng=lng)])
        pinned = self.nest(service)
        self.pins.write_text("{broken")
        self.assertEqual(self.nest(service), pinned)         # the last good pins
        self.assertTrue(service.pins.error)
        self.spots.write_text("{broken")
        self.pins.unlink()
        self.assertIsNotNone(self.nest(self.service()))
        self.assertEqual(self.spots.with_name(self.spots.name + ".damaged").read_text(), "{broken")

    def test_a_hand_placed_point_gets_its_cell_and_ground(self):
        service = self.service()
        lat, lng = self.proj.latlng(5, 5)
        point = service.point(lat, lng)
        self.assertEqual((point["lat"], point["lng"]), (round(lat, 6), round(lng, 6)))
        self.assertEqual((point["cell"], point["biomes"]), (str(self.cell), [pl.GRASSLAND]))
        for bad in ((91, 0), (0, 181), (float("nan"), 0), ("10", 0), (True, 0)):
            with self.assertRaises(ValueError, msg=bad):
                service.point(*bad)

    def test_pin_document_rules(self):
        check = lambda **v: placement_policy.nemeton_pins(dict(dict(schemaVersion=1, pins=[], removed=[]), **v), pl.CELL_LEVEL)
        lat, lng = self.proj.latlng(0, 0)
        near = self.proj.latlng(20, 20)
        ok = check(pins=[dict(id="a", lat=lat, lng=lng)], removed=[str(self.cell)])
        self.assertEqual(ok["pins"][0]["cell"], str(self.cell))
        self.assertEqual(ok["removed"], [])                  # a pin wins over the removal of its own cell
        self.assertEqual(check(removed=[str(self.cell), str(self.cell)])["removed"], [str(self.cell)])
        lineup = check(pins=[dict(id="a", lat=lat, lng=lng, template="den", family=7)])["pins"][0]
        self.assertEqual((lineup["template"], lineup["family"]), ("den", 7))     # a chosen line-up (0.5.1)
        for bad in (dict(pins=[dict(id="a", lat=lat, lng=lng), dict(id="b", lat=near[0], lng=near[1])]),
                    dict(pins=[dict(id="a", lat=91, lng=0)]), dict(pins=[dict(id="a", lat=float("nan"), lng=0)]),
                    dict(pins=[dict(id="a b", lat=0, lng=0)]), dict(pins=[dict(id="a", lat="0", lng=0)]),
                    dict(pins=[dict(id="a", lat=0, lng=0, extra=1)]), dict(removed=[self.cell]),
                    dict(pins=[dict(id="a", lat=0, lng=0, template="boss")]), dict(pins=[dict(id="a", lat=0, lng=0, family="7")]),
                    dict(pins=[dict(id="a", lat=0, lng=0, family=0)]),
                    dict(removed=["12"]), dict(removed=[str(s2cells.cell_of(10, 20, 13))]), dict(extra=1)):
            with self.assertRaises(ValueError, msg=bad):
                check(**bad)


if __name__ == "__main__":
    unittest.main()
