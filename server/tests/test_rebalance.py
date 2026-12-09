"""0.3.0's rebalance and its presets (Revival by default, Vanilla built in): quest and daily rewards, experience, level-ups,
bags, trinket bonuses, summoning scrolls, consumables and the texts the hook gives the game. Synthetic profiles only."""
import gzip
import json
import struct
import time
import unittest
import urllib.request

import test_prototype as base
from test_tasks import TaskTests

I, Q, Reader = base.I, base.Q, base.Reader
SPECIES = {s['monster_id']: s for s in base.WORLD['species']}


def modifiers(data):
    r = Reader(data)
    r.integer()
    return {r.integer(): (r.integer(), r.integer()) for _ in range(r.integer())}   # id: (start, expiry)


class RebalanceTests(TaskTests):
    def edit(self, name, change):
        path = self.profile_file(name)
        profile = json.loads(path.read_text())
        change(profile['Player'])
        path.write_text(json.dumps(profile))

    world = base.PrototypeTests.tuned

    def saved_profile(self, c):
        c.rpc(3); c.rpc(3)      # the first request saves the profile after its answer; the second waits for that

    def static(self, server):
        with urllib.request.urlopen(f'http://127.0.0.1:{server.http}/staticdata', timeout=2) as response:
            return json.loads(gzip.decompress(response.read()))

    def griffin(self, c):
        return Reader(c.rpc(57, self.completion_body({}, instance=base.GRIFFIN, output='griffin_1'))).end_graph()

    def test_quest_endings_pay_the_presets_table(self):
        server, c = self.reconstructed()
        done = self.griffin(c)
        self.assertEqual((done['exp'], done['gold'], done['potions']), (500, 100, {205: 2}))   # Revival
        self.assertEqual(self.inventory(c)['potions'].get(205), 2)
        self.assertEqual(self.griffin(c)['exp'], 0)                                            # an ending pays once
        server = self.start('test-vanilla', dict(self.RECONSTRUCTED, **self.world('vanilla')))
        done = self.griffin(self.client(server))
        self.assertEqual((done['exp'], done['gold'], done['potions']), (250, 45, {}))            # the wiki's v1.1 amounts

    def test_a_fight_pays_by_rarity_and_after_a_server_restart(self):
        server, c = self.task_server(self.kills(1))
        r = Reader(c.rpc(111, I(16) + I(1) + I(1000000) + I(1000000)))
        self.assertEqual(r.byte(), 1)
        group, = self.summoned_groups(r)
        monster, instance, _ = group['monsters'][0]
        self.assertEqual(c.rpc(113, Q(instance)), b'\1')
        server.stop()                                            # the encounter outlives a restart
        self.assertEqual(self.saved_fight()['InstanceId'], instance)
        server, c = self.task_server(self.kills(1))
        end = self.combat_end(Reader(c.rpc(114, bytes([1]) + I(13) + I(0) * 13 + bytes([0]))))
        self.assertEqual(end['base'], {1: 100, 2: 250, 3: 600}[SPECIES[monster]['rarity']])
        server.stop()
        self.assertIsNone(self.saved_fight())

    def saved_fight(self):
        return json.loads(self.profile_file('tasks').read_text())['Player'].get('Fight')

    def test_daily_claims_pay_scaled_gold_experience_and_an_item(self):
        server, c = self.task_server(self.kills(1))
        tasks, _, _ = self.daily(c)
        task = next(iter(tasks))
        gold = next(d['gold'] for d in self.kills(1) if d['id'] == task)
        rows = {r['id']: r['reward'] for r in self.static(server)['daily_quests']}
        self.assertEqual(rows[task], round(1.5 * gold))          # tasks.goldPercent 150 in the panel's row
        self.fight(c)
        before, items = self.player_info(c), self.inventory(c)
        self.assertEqual(self.claim(c, task)[0], 0)
        after, items_after = self.player_info(c), self.inventory(c)
        self.assertEqual((after['gold'] - before['gold'], after['exp'] - before['exp']), (round(1.5 * gold), 200))
        count = lambda inv: sum(sum(m.values()) for k, m in inv.items() if k != 'bag')
        self.assertEqual(count(items_after) - count(items), 1)   # one item from the daily pool

    def test_a_lost_level_up_window_comes_again_after_the_next_boot(self):
        server, c = self.reconstructed()
        self.saved_profile(c)
        server.stop()
        self.edit('test-fresh', lambda p: p.update(Exp=3000, LevelAnnounced=3, LevelShown=2))
        server, c = self.reconstructed()
        # The boot's experience sets the level the game compares a LevelUp push with, so it stops below level 3 until
        # that window is shown; the game's own GetPlayerInfo after the window reads the whole amount.
        info = Reader(base.decode_batch(c.rpc(115))[3]); info.byte(); info.string(); info.integer()
        self.assertEqual(info.integer(), 2999)
        c.rpc(119)
        c.rpc(3)
        c.rpc(3)                # a push follows a reply: the next request reads it
        self.assertEqual([level for method, body in c.pushes if method == 31 for level in [struct.unpack('>i', body[:4])[0]]], [3])
        c.rpc(3)
        self.assertEqual(len([p for p in c.pushes if p[0] == 31]), 1)
        self.assertEqual(server.state()['player'].get('levelShown', 3), 3)

    def test_a_retried_fight_brings_its_level_up_window_again(self):
        # The game retries a request whose answer it lost; the LevelUp push written behind that answer was lost with it.
        server, c = self.reconstructed()
        self.saved_profile(c)
        server.stop()
        self.edit('test-fresh', lambda p: p.update(Exp=950, LevelAnnounced=1, LevelShown=1))
        server, c = self.reconstructed()
        r = Reader(c.rpc(111, I(16) + I(1) + I(1) + I(1)))
        self.assertEqual(r.byte(), 1)
        group, = self.summoned_groups(r)
        self.assertEqual(c.rpc(113, Q(group['monsters'][0][1])), b'\1')
        body = bytes([1]) + I(13) + I(0) * 13 + b'\0'
        won = c.rpc(114, body)
        self.assertEqual(c.rpc(114, body, repeat=True), won)   # (it reads the first answer's push on the way)
        c.rpc(3)                # a push follows a reply: the next request reads it
        self.assertEqual([struct.unpack('>i', p[:4])[0] for m, p in c.pushes if m == 31], [2, 2])

    def test_the_original_level_table_keeps_each_players_level(self):
        server, c = self.reconstructed()
        self.saved_profile(c)
        server.stop()
        self.edit('test-fresh', lambda p: p.update(Exp=45000 + 4500, LevelAnnounced=10))   # level 10, half way to 11
        server = self.start('test-fresh', dict(self.RECONSTRUCTED, **self.world('revival', **{'xp.vanillaCurve': 1})))
        c = self.client(server)
        c.rpc(115)
        thresholds = {r['id']: r['exp_threshold'] for r in self.static(server)['level_ups']}
        self.assertEqual((thresholds[2], thresholds[10], thresholds[11], thresholds[40]), (1000, 27000, 33000, 3877000))
        self.assertEqual(self.player_info(c)['exp'], 27000 + 2700)                             # still 45 % of the way to 11
        server.stop()
        server = self.start('test-fresh', self.RECONSTRUCTED)                                   # and back
        c = self.client(server)
        c.rpc(115)
        self.assertEqual(self.player_info(c)['exp'], 45000 + 4500)

    def test_bags_count_quest_slots_and_trinkets(self):
        server, c = self.task_server(self.kills(1))
        self.assertEqual(self.inventory(c)['bag'], 400)                                        # Revival's start
        server.stop()
        def change(p):
            p['Story'] = dict(p.get('Story') or {'Active': [], 'Started': [], 'Finished': []}, Outputs=[1179])  # Mushrooming 1st
            p.setdefault('Story', {}).setdefault('Active', []); p['Story'].setdefault('Started', []); p['Story'].setdefault('Finished', [])
            p['Tasks']['Achievements'] = {'20011': 1790000000, '20024': 1790000000, '20001': 1790000000}
        self.edit('tasks', change)
        server, c = self.task_server(self.kills(1))
        self.assertEqual(self.inventory(c)['bag'], 400 + 400 + 200)
        # The trinkets' bonuses: an attack modifier (permanent, not removable), the journal's station.
        live = modifiers(c.rpc(91))
        self.assertEqual(live[921][1], -1)
        c.rpc(92, I(921))
        self.assertIn(921, modifiers(c.rpc(91)))
        r = Reader(c.rpc(69)); r.byte()
        stations = [struct.unpack('>qiiii', r.take(24)) for _ in range(r.integer())]
        self.assertIn((1020024, 1, -1, 0, 0), [(s[0], s[1], s[2], 0, 0) for s in stations])
        rows = [r for r in self.static(server)['player_modifier_to_effect'] if r['item_id'] == 921]
        self.assertEqual([(r['effect_id'], r['power'], r['effect_apply_type_id']) for r in rows], [(30, 20, 22)])
        # Vanilla: no trinket bonuses, the original bag.
        server.stop()
        server, c = self.task_server(self.kills(1), extra=self.world('vanilla'))
        self.assertEqual(self.inventory(c)['bag'], 200)
        self.assertNotIn(921, modifiers(c.rpc(91)))

    def test_summoning_scrolls_follow_their_descriptions(self):
        server, c = self.task_server(self.kills(1))
        server.stop()
        self.edit('tasks', lambda p: p.update(Gold=1000, Items=dict(p['Items'], summoning_scrolls={'6': 1, '4': 1})))
        server, c = self.task_server(self.kills(1))
        r = Reader(c.rpc(111, I(16) + I(6) + I(1000000) + I(1000000)))
        self.assertEqual(r.byte(), 1)
        group, = self.summoned_groups(r)
        self.assertEqual(len(group['monsters']), 5)
        self.assertTrue(all(SPECIES[m[0]]['family'] == 2 for m in group['monsters']))         # 5 random draconids
        # A legendary scroll summons a legendary at level 1 too: the level gate is the world's, a scroll names its rarity.
        r = Reader(c.rpc(111, I(16) + I(4) + I(1000000) + I(1000000)))
        self.assertEqual(r.byte(), 1)
        group, = self.summoned_groups(r)
        self.assertEqual([SPECIES[m[0]]['rarity'] for m in group['monsters']], [3])
        self.assertEqual(self.inventory(c)['scrolls'], {})
        # The shop sells them (Alchemy, beside the baits), one at a time.
        bundles = {b['id']: b for b in self.static(server)['shop_bundles']}
        self.assertEqual(bundles[5003]['gold_price'], 120)                                      # Revival's lesser scroll
        r = Reader(c.rpc(75, I(5003) + Q(42)))
        self.assertEqual(r.byte(), 1)
        self.assertEqual(self.inventory(c)['scrolls'], {3: 1})

    def test_boosters_and_weather_items_are_used_from_the_inventory(self):
        server, c = self.reconstructed()
        self.saved_profile(c)
        server.stop()
        self.edit('test-fresh', lambda p: p.update(Items=dict(p['Items'], consumables={'1': 1, '3': 1, '4': 1})))
        server, c = self.reconstructed()
        self.assertEqual(self.inventory(c)['consumables'], {1: 1, 3: 1, 4: 1})
        r = Reader(c.rpc(99, I(1)))
        ok, item, expiry = r.byte(), r.integer(), r.integer()
        self.assertEqual((ok, item), (1, 1))
        self.assertAlmostEqual(expiry, time.time() + 1800, delta=120)
        self.assertEqual(self.inventory(c)['consumables'], {3: 1, 4: 1})
        self.assertEqual(c.rpc(99, I(1))[0], 0)                                                # none left
        self.assertEqual(self.griffin(c)['exp'], 1000)                                         # +100 % while it lasts
        where = struct.pack('>ff', 12.3, 45.6)
        self.assertEqual(c.rpc(67, where), I(6))                                               # no weather service: clear
        self.assertEqual(c.rpc(99, I(3))[0], 1)
        self.assertEqual(c.rpc(67, where), I(3))                                               # rain for an hour
        self.assertEqual(c.rpc(99, I(4))[0], 1)
        self.assertEqual(c.rpc(67, where), I(5))                                               # fog replaces it
        live = modifiers(c.rpc(91))
        self.assertIn(22, live)                                                                # the original fog modifier id
        self.assertNotIn(12, live)
        consumables = {r['id']: r for r in self.static(server)['consumables']}
        self.assertEqual((consumables[1]['slug'], consumables[1]['duration']), ('xp_booster', 1800))

    def test_packs_open_from_the_inventory(self):
        server, c = self.reconstructed()
        self.saved_profile(c)
        server.stop()
        self.edit('test-fresh', lambda p: p.update(Items=dict(p['Items'], friend_packs={'1': 3})))
        server, c = self.reconstructed()
        before = self.inventory(c)['ingredients']
        reply = Reader(c.rpc(109, I(1) + I(2)))                                              # Remove, named Open: two packs
        self.assertEqual((reply.byte(), reply.integer(), reply.integer()), (1, 1, 2))
        found = {}
        for _ in range(reply.integer()):                       # what they held (the game leaves it unread; hook.js shows it)
            item_type, item, amount = reply.integer(), reply.integer(), reply.integer()
            self.assertEqual(item_type, 1)                                                     # Revival's pack: ingredients
            found[item] = amount
        self.assertEqual(reply.pos, len(reply.data))
        self.assertIn(sum(found.values()), range(6, 25))                                       # three draws a pack, 1-4 each
        after = self.inventory(c)['ingredients']
        self.assertEqual({i: after.get(i, 0) - before.get(i, 0) for i in after if after.get(i, 0) != before.get(i, 0)}, found)
        with urllib.request.urlopen(f'http://127.0.0.1:{server.http}/revival/texts', timeout=2) as response:
            texts = json.loads(response.read())
        self.assertEqual(texts['replace']['REVIVAL/OPEN_PACK']['en'], 'Open')
        self.assertEqual(texts['append']['ITEMS/DESCRIPTIONS/PACKS/PACK_HERBALIST']['en'], '\nNow and then it also holds rarer finds.')
        # Vanilla: Remove throws the pack away, the button keeps its name, and the pack (herbs or roots) its description
        server.stop()
        server, c = self.reconstructed(env=self.world('vanilla'))
        self.assertEqual(c.rpc(109, I(1) + I(1)), b'\1' + I(1) + I(1))
        self.assertEqual(self.inventory(c)['ingredients'], after)
        with urllib.request.urlopen(f'http://127.0.0.1:{server.http}/revival/texts', timeout=2) as response:
            texts = json.loads(response.read())
        self.assertNotIn('REVIVAL/OPEN_PACK', texts['replace'])
        self.assertNotIn('ITEMS/DESCRIPTIONS/PACKS/PACK_HERBALIST', texts['append'])

    def test_deflects_pay_as_perfect_parries_only_on_revival(self):
        # With Hit Reflection the game counts every perfect parry as a deflect (Details[3]): Revival pays them as parries.
        details = [0] * 13
        details[11], details[3] = 3, 2
        body = bytes([1]) + I(13) + b''.join(I(v) for v in details) + b'\0'
        for preset, values, parry in (('revival', {}, 75), ('vanilla', {}, 45), ('revival', {'xp.perfectParry': 30}, 150)):
            with self.subTest(preset=preset, values=values):
                server, c = self.reconstructed(f'test-parry-{preset}-{len(values)}', env=self.world(preset, **values))
                r = Reader(c.rpc(111, I(16) + I(1) + I(1) + I(1)))
                self.assertEqual(r.byte(), 1)
                group, = self.summoned_groups(r)
                self.assertEqual(c.rpc(113, Q(group['monsters'][0][1])), b'\1')
                self.assertEqual(self.combat_end(Reader(c.rpc(114, body)))['parry'], parry)
                server.stop()

    def test_potions_and_oils_last_half_an_hour_in_their_slots(self):
        # Tuning combat.lastingMinutes (Revival 30, Vanilla 0): a potion or oil spent on a fight becomes a modifier with the item's
        # own effects, kept out of the game's modifiers during the fight it was taken for (that fight has it already). At the
        # fight's end the game is given each one as AddPlayerModifier's reply (90), which puts it in the effects panel.
        def fight(c):
            r = Reader(c.rpc(111, I(16) + I(1) + I(1) + I(1)))
            self.assertEqual(r.byte(), 1)
            group, = self.summoned_groups(r)
            self.assertEqual(c.rpc(113, Q(group['monsters'][0][1])), b'\1')
            c.rpc(114, bytes([1]) + I(13) + I(0) * 13 + b'\0')
        for preset in ('revival', 'vanilla'):
            with self.subTest(preset=preset):
                name = 'test-lasting-' + preset
                server, c = self.reconstructed(name, env=self.world(preset))
                if preset == 'revival':
                    data = self.static(server)
                    self.assertIn({'id': 10201, 'slug': 'lasting_potion_thunderbolt'}, data['player_modifiers'])
                    own = [dict(r, item_id=10201) for r in data['potion_to_effect'] if r['item_id'] == 201]
                    self.assertEqual([r for r in data['player_modifier_to_effect'] if r['item_id'] == 10201], own)
                    self.assertTrue(any(r['item_id'] == 10302 for r in data['player_modifier_to_effect']))
                self.saved_profile(c)
                server.stop()
                self.edit(name, lambda p: p.update(Items=dict(p['Items'], potions={'201': 3, '202': 3}, oils={'301': 2, '302': 2})))
                c = self.client(self.start(name, dict(self.RECONSTRUCTED, **self.world(preset))))
                c.rpc(119)   # the post-sync gate: from here the session gets pushes
                lasting = lambda: {k: v for k, v in modifiers(c.rpc(91)).items() if k >= 10000}
                def added():
                    pushed = [struct.unpack('>5i', body) for method, body in c.pushes if method == 90]
                    c.pushes.clear()
                    return {m: (start, expire) for _, result, m, start, expire in pushed if result == 0}
                self.assertEqual(c.rpc(89, I(301) + I(1) + I(201)), b'\1')   # Thunderbolt and the basic oil for a fight
                self.assertEqual(lasting(), {})
                c.pushes.clear()
                fight(c)
                if preset == 'vanilla':
                    self.assertEqual(lasting(), {})
                    self.assertEqual(added(), {})
                    continue
                after = lasting()
                self.assertEqual(set(after), {10201, 10301})
                self.assertAlmostEqual(after[10201][1], time.time() + 1800, delta=60)
                self.assertEqual(added(), {m: (after[m][0], after[m][1]) for m in after})
                # One potion slot: Swift replaces Thunderbolt, and the necrophage oil the basic one
                self.assertEqual(c.rpc(89, I(302) + I(1) + I(202)), b'\1')
                self.assertEqual(lasting(), {})
                self.griffin(c)   # a story fight, ended by its graph (EndBehaviourGraph)
                self.assertEqual(set(lasting()), {10202, 10302})
                self.assertEqual(set(added()), {10202, 10302})

    def test_lasting_potions_are_improved_while_manticore_armor_is_worn(self):
        # The game improves drunk potions by a factor, and never modifiers (Player.PrepareEffects), so they have improved rows.
        server, c = self.reconstructed('test-lasting-manticore', env=self.world('revival'))
        data = self.static(server)
        rows = lambda item: [(r['effect_id'], r['power']) for r in data['player_modifier_to_effect'] if r['item_id'] == item]
        self.assertEqual(rows(20201), [(41, 66)])      # Thunderbolt: 33 % doubled
        self.assertEqual(rows(10201), [(41, 33)])
        self.assertEqual(rows(20208), [(21, 100), (20, 200)])    # every effect of a potion, as its factor would do
        self.assertFalse([r for r in data['player_modifier_to_effect'] if r['item_id'] == 20301])   # oils have no factor
        self.saved_profile(c)
        server.stop()
        def equip(p):
            p['Items'] = dict(p['Items'], potions={'201': 3})
            p['Equipment'] = dict(p.get('Equipment') or {'Swords': [1], 'Sword': 1, 'Armor': 7}, Armors=[5, 7])
        self.edit('test-lasting-manticore', equip)
        server = self.start('test-lasting-manticore', dict(self.RECONSTRUCTED, **self.world('revival')))
        c = self.client(server)
        c.rpc(119)
        self.assertEqual(c.rpc(89, I(-1) + I(1) + I(201)), b'\1')
        r = Reader(c.rpc(111, I(16) + I(1) + I(1) + I(1)))
        self.assertEqual(r.byte(), 1)
        group, = self.summoned_groups(r)
        self.assertEqual(c.rpc(113, Q(group['monsters'][0][1])), b'\1')
        c.rpc(114, bytes([1]) + I(13) + I(0) * 13 + b'\0')
        lasting = lambda: {k for k in modifiers(c.rpc(91)) if k >= 10000}
        self.assertEqual(lasting(), {10201})
        c.pushes.clear()
        c.rpc(11, I(5))     # Manticore on: the game is told at once
        c.rpc(3)
        self.assertTrue(any(method == 91 for method, _ in c.pushes))
        self.assertEqual(lasting(), {20201})
        c.rpc(11, I(7))     # and off
        self.assertEqual(lasting(), {10201})
        c.rpc(11, I(5))
        c.rpc(92, I(20201))  # the game removes it by the id it has; saved progress keeps the plain one
        self.assertEqual(lasting(), set())
        server.stop()

    # A varied nemeton's window pays by its line-up (Rewards page): (bounty, clearing experience) -> the monsters' rarities.
    LINE_UPS = {(60, 300): (1, 1, 1), (100, 500): (1, 1, 2), (125, 600): (1, 1, 2), (175, 800): (1, 2, 2), (300, 1200): (2, 2, 3)}

    def nest_world(self, name, level, exp, cells=6, change=None):
        ids = [0x4704440000000000 + (k << 40) for k in range(cells)]
        url, _ = self.playable_service(lambda ids, epoch: {i: {'center': [10.0, 20.0], 'places': [
            {'id': f'lab-{int(i):016x}-{epoch}-{n}', 'lat': 10.0 + n / 1000, 'lng': 20.0, 'biomes': [1], 'kind': 'path'}
            for n in range(6)]} for i in ids})
        env = dict(self.RECONSTRUCTED, Playable__Url=url, **self.world('revival'))
        server, c = self.reconstructed(name, env=env)
        self.saved_profile(c)
        server.stop()
        def edit(player):
            player.update(Exp=exp, LevelAnnounced=level, Curve=3)
            if change: change(player)
        self.edit(name, edit)
        server = self.start(name, env)
        c = self.client(server)
        c.rpc(119)
        # at most 50 cells a request (the map service takes 64; the game asks for 9)
        return server, c, env, [I(len(part)) + b''.join(Q(cell) for cell in part) for part in
                                (ids[n:n + 50] for n in range(0, cells, 50))]

    def test_any_monster_can_stand_in_a_nemeton_by_line_up(self):
        for level, exp in ((10, 45000), (20, 222100)):
            with self.subTest(level=level):
                server, c, _, requests = self.nest_world(f'line-ups-{level}', level, exp, cells=150)
                nests = [nest for request in requests for nest in self.locations_by_cell(c.rpc(40, request))['nests']]
                self.assertGreater(len(nests), 100)
                windows = [self.nest_state(c.rpc(52, Q(n['instance']))) for n in nests]
                self.assertEqual([w['monsters'] for w in windows],
                                 [self.nest_state(c.rpc(52, Q(n['instance'])))['monsters'] for n in nests])   # the same all day
                for nest, window in zip(nests, windows):
                    monsters, pay = window['monsters'], (window['gold'], window['exp'])
                    self.assertEqual(tuple(SPECIES[m]['rarity'] for m in monsters), self.LINE_UPS[pay], window)
                    self.assertEqual(len(set(monsters)), 3, window)
                    self.assertEqual(nest['boss'], monsters[2])
                    self.assertEqual(len({SPECIES[m]['family'] for m in monsters}), 3 if pay == (125, 600) else 1, window)
                    if level == 10:   # the level gate: nothing with three skulls before level 15
                        self.assertLessEqual(max(SPECIES[m]['skulls'] for m in monsters), 2, window)
                pays = {(w['gold'], w['exp']) for w in windows}
                self.assertEqual(pays, set(self.LINE_UPS) - ({(300, 1200)} if level == 10 else set()))
                seen = {m for w in windows for m in w['monsters']}
                self.assertGreater(len(seen), 60)
                self.assertEqual(len({SPECIES[m]['family'] for m in seen}), 10)
                server.stop()

    def test_baits_bring_line_ups_that_pay_their_rows_and_the_rare_ones_sell_weekly(self):
        server, c, env, requests = self.nest_world('baits', 20, 222100, change=lambda p: p.update(
            Gold=5000, Items={'lures': {'502': 1}}))
        nests = [n['instance'] for n in self.locations_by_cell(c.rpc(40, requests[0]))['nests']]
        def one_time():
            r = Reader(c.rpc(83))
            self.assertEqual(r.byte(), 1)
            return set(r.ints())
        clear = lambda nest: self.nest_end(c.rpc(53, self.nest_combat(True, nest)))
        rarities = lambda window: tuple(SPECIES[m]['rarity'] for m in window['monsters'])
        self.assertEqual(c.rpc(75, I(1512) + Q(1))[:5], b'\1' + I(1512))
        self.assertEqual(c.rpc(75, I(1513) + Q(2))[:5], b'\1' + I(1513))
        self.assertEqual(self.player_info(c)['gold'], 3000)
        self.assertEqual(c.rpc(75, I(1512) + Q(3))[0], 0)                                        # one a week
        self.assertEqual(self.player_info(c)['gold'], 3000)
        self.assertEqual(one_time(), {1512, 1513})
        # The rare bait: a common and two rares, its pay in the window, and two more remains of the boss's family
        c.rpc(52, Q(nests[0]))
        clear(nests[0])
        c.rpc(52, Q(nests[0]))
        lured = self.nest_state(c.rpc(18, Q(nests[0]) + I(512)))
        self.assertEqual((lured['state'], lured['gold'], lured['exp'], rarities(lured)), (3, 175, 800, (1, 2, 2)))
        self.assertEqual(self.nest_state(c.rpc(52, Q(nests[0])))['monsters'], lured['monsters'])
        won = clear(nests[0])
        self.assertEqual(won['clearing'], 800)
        family = SPECIES[lured['monsters'][2]]['family']
        remains = {1: 104, 2: 105, 3: 106, 4: 107, 5: 108, 6: 109, 7: 110, 8: 111, 10: 112, 11: 113}[family]
        fights = sum(1 + (SPECIES[m]['difficulty'] > 1) for m in lured['monsters'] if SPECIES[m]['family'] == family)
        self.assertEqual(won['loot'].count(remains), fights + 2)
        # The legendary bait: two rares and a legendary, a summoning scroll that arrives without the game asking
        c.rpc(52, Q(nests[1]))
        clear(nests[1])
        c.rpc(52, Q(nests[1]))
        lured = self.nest_state(c.rpc(18, Q(nests[1]) + I(513)))
        self.assertEqual((lured['gold'], lured['exp'], rarities(lured)), (300, 1200, (2, 2, 3)))
        c.pushes.clear()
        self.assertEqual(clear(nests[1])['clearing'], 1200)
        self.assertEqual(self.inventory(c)['lures'], {502: 1})
        self.assertIn(5, [method for method, _ in c.pushes])
        self.assertEqual(server.state()['player']['items']['summoning_scrolls'], {'2': 1})   # the game lists them with its tasks on
        # A family bait brings its own family, also one the old classes did not have (cursed, 11)
        c.rpc(52, Q(nests[2]))
        clear(nests[2])
        c.rpc(52, Q(nests[2]))
        lured = self.nest_state(c.rpc(18, Q(nests[2]) + I(502)))
        self.assertEqual({SPECIES[m]['family'] for m in lured['monsters']}, {11})
        self.assertIn((lured['gold'], lured['exp']), [(60, 300), (100, 500), (175, 800)])
        # The next week the shop has them again
        server.stop()
        self.edit('baits', lambda p: p.update(WeeklyBundles={k: v - 1 for k, v in p['WeeklyBundles'].items()}))
        c = self.client(self.start('baits', env))
        self.assertEqual(one_time(), set())
        self.assertEqual(c.rpc(75, I(1512) + Q(4))[:5], b'\1' + I(1512))
        self.assertEqual(self.inventory(c)['lures'].get(512), 1)
        self.assertEqual(one_time(), {1512})

    def test_the_vanilla_shop_keeps_its_five_baits(self):
        server, c = self.reconstructed('vanilla-baits', env=self.world('vanilla'))
        data = self.static(server)
        self.assertEqual([row['item_id'] for row in data['shop_lures']], [501, 503, 507, 508, 510])
        self.assertEqual({row['id']: row['gold_price'] for row in data['shop_bundles'] if 1500 <= row['id'] < 1600},
                         {1000 + i: 200 for i in (501, 503, 507, 508, 510)})
        server.stop()

    def test_a_skill_reset_costs_orens(self):
        # Tuning skills.resetCost (Revival 250, Vanilla no reset at all): the wallet pays, and is told; nothing is charged for nothing.
        server, c = self.reconstructed('reset-cost', env=self.world('revival'))
        self.saved_profile(c)
        data = self.static(server)
        starting = {row['id'] for row in data['player_starting_skills']}
        learned = next(row['id'] for row in data['skills'] if row['id'] not in starting)
        with urllib.request.urlopen(f'http://127.0.0.1:{server.http}/revival/texts', timeout=2) as response:
            texts = json.loads(response.read())
        self.assertEqual(texts['replace']['REVIVAL/RESET_SKILLS_SURE']['en'], '250 orens?')
        self.assertEqual(texts['replace']['REVIVAL/RESET_SKILLS_POOR']['pl'], 'Za mało monet')
        def seed(gold, skills):
            nonlocal server
            server.stop()
            self.edit('reset-cost', lambda p: p.update(Gold=gold, Skills=sorted(starting | set(skills))))
            server = self.start('reset-cost', dict(self.RECONSTRUCTED, **self.world('revival')))
            client = self.client(server)
            client.rpc(119)
            return client
        c = seed(249, [learned])
        self.assertEqual(c.rpc(2002)[0], 0)
        self.assertEqual(self.player_info(c)['gold'], 249)
        self.assertIn(learned, Reader(base.decode_batch(c.rpc(115))[63]).ints())
        c = seed(300, [learned])
        c.pushes.clear()
        reply = Reader(c.rpc(2002))
        self.assertEqual(reply.byte(), 1)
        self.assertGreater(reply.integer(), 0)
        self.assertEqual(self.player_info(c)['gold'], 50)
        self.assertIn(3, [method for method, _ in c.pushes])
        c = seed(300, [])
        self.assertEqual(c.rpc(2002)[0], 1)
        self.assertEqual(self.player_info(c)['gold'], 300)
        # The details' button names its skill (0.5.1): Aard's rank, Shock Wave and Aard Intensity (which need it) come back
        # for one fee; Quen and Muscle Memory stay.
        c = seed(300, [37, 39, 82, 44, 38, 4])
        reply = Reader(c.rpc(2002, struct.pack('>i', 37)))
        self.assertEqual((reply.byte(), reply.integer()), (1, 5 + 1 + 3 + 9))
        self.assertEqual(self.player_info(c)['gold'], 50)
        self.assertEqual(set(Reader(base.decode_batch(c.rpc(115))[63]).ints()) - starting, {38, 4})

    def test_levels_go_to_99_and_experience_saved_past_40_counts_once(self):
        server, c = self.reconstructed()
        self.saved_profile(c)
        rows = self.static(server)['level_ups']
        thresholds = {r['id']: r['exp_threshold'] for r in rows}
        points = {r['id']: r['skill_points'] for r in rows}
        # Past 40 each level costs 1 % more than the one before (Tuning xp.maxLevel 99)
        expected = 2000100
        for n in range(1, 60):
            expected += round(157100 * 1.01 ** n / 100) * 100
        self.assertEqual((len(rows), thresholds[41], thresholds[99]), (99, 2000100 + 158700, expected))
        self.assertEqual([points[level] for level in (2, 40, 41, 44, 45, 95, 99)], [5, 5, 0, 0, 1, 1, 0])
        self.assertEqual(sum(points[level] for level in range(41, 100)), 11)
        server.stop()
        # A save capped at 40 with experience past level 46 gets level 45's point at the next start, once
        self.edit('test-fresh', lambda p: (p.update(Exp=thresholds[46] + 10, LevelAnnounced=40, LevelShown=40, SkillPoints=7),
                                           p.pop('PointsLevel', None)))
        for _ in range(2):
            server = self.start('test-fresh', self.RECONSTRUCTED)
            c = self.client(server)
            skills = Reader(base.decode_batch(c.rpc(115))[63]); skills.ints()
            self.assertEqual(skills.integer(), 8)
            self.saved_profile(c)
            self.assertEqual(json.loads(self.profile_file('test-fresh').read_text())['Player']['PointsLevel'], 46)
            server.stop()
        # Vanilla keeps the original 40 levels
        server = self.start('test-fresh', dict(self.RECONSTRUCTED, **self.world('vanilla')))
        self.assertEqual(len(self.static(server)['level_ups']), 40)

    def test_the_late_levels_cost_more_and_keep_each_players_level(self):
        server, c = self.reconstructed()
        self.saved_profile(c)
        thresholds = {r['id']: r['exp_threshold'] for r in self.static(server)['level_ups']}
        self.assertEqual((thresholds[10], thresholds[20], thresholds[21], thresholds[30], thresholds[40]),
                         (45000, 222100, 256600, 788700, 2000100))
        server.stop()
        # A save from before 0.5.0 has no table of its own (level 29 at 420000 on the old one, with 14000 of 29000 done)
        self.edit('test-fresh', lambda p: p.update(Exp=420000, LevelAnnounced=29, Curve=None))
        server = self.start('test-fresh', self.RECONSTRUCTED)
        c = self.client(server)
        c.rpc(115)
        self.assertEqual(self.player_info(c)['exp'], 707000 + 14000 * (788700 - 707000) // 29000)
        c.rpc(115)    # and only once
        self.assertEqual(self.player_info(c)['exp'], 707000 + 14000 * (788700 - 707000) // 29000)
        server.stop()
        # A save from the milder test table of 2026-11-05 moves the same way (level 29 began at 475600 there)
        self.edit('test-fresh', lambda p: p.update(Exp=475600, LevelAnnounced=29, Curve=2))
        c = self.client(self.start('test-fresh', self.RECONSTRUCTED))
        c.rpc(115)
        self.assertEqual(self.player_info(c)['exp'], 707000)

    def test_a_won_fight_pays_orens_by_rarity_and_difficulty(self):
        # Tuning rewards.fightGold* (Revival 1-3, 5-10 and 15-20 orens by rarity and 25 % more a difficulty tier, Vanilla
        # none), into the purse, and pushed (2003) to a game with the hook, which shows them in the fight's summary.
        for preset in ('revival', 'vanilla'):
            with self.subTest(preset=preset):
                server, c = self.task_server(self.kills(1), name='orens-' + preset, extra=self.world(preset))
                c.rpc(2002)   # the hook's own request (a skill reset, nothing to give back): this game has the hook
                r = Reader(c.rpc(111, I(16) + I(1) + I(1000000) + I(1000000)))
                self.assertEqual(r.byte(), 1)
                group, = self.summoned_groups(r)
                monster, instance, _ = group['monsters'][0]
                self.assertEqual(c.rpc(113, Q(instance)), b'\1')
                before = self.player_info(c)['gold']
                c.pushes.clear()
                c.rpc(114, bytes([1]) + I(13) + I(0) * 13 + b'\0')
                orens = self.player_info(c)['gold'] - before
                pushed = [struct.unpack('>i', body)[0] for method, body in c.pushes if method == 2003]
                least, most = base.fight_orens(monster)
                if preset == 'vanilla':
                    self.assertEqual((orens, pushed), (0, []))
                else:
                    self.assertTrue(least <= orens <= most, orens)
                    self.assertEqual(pushed, [orens])
                server.stop()

    def test_the_hook_texts_follow_the_preset(self):
        server, c = self.task_server(self.kills(1))
        with urllib.request.urlopen(f'http://127.0.0.1:{server.http}/revival/texts', timeout=2) as response:
            texts = json.loads(response.read())
        silver = texts['replace']['MONSTERS/DESCRIPTIONS/BASILISKWHITE/INFO_2']
        self.assertEqual(silver, '[0{**UI/PANELS/BESTIARY/OCCURANCE**}0]: ' + ''.join(
            f'**MONSTERS/OCCURANCE/{t}**\n' for t in SPECIES[110]['tags']))
        # the server's own texts come in the game's nine languages
        lizard = texts['append']['ACHIEVEMENTS/DESCRIPTIONS/TROPHY_LIZARD_SLAYER']
        self.assertEqual(set(lizard), {'en', 'pl', 'de', 'es', 'it', 'fr', 'ru', 'pt', 'ja'})
        self.assertEqual(lizard['en'], '\nBonus: +15% experience and +20% attack against draconids')
        self.assertEqual(lizard['pl'], '\nPremia: +15% doświadczenia i +20% do ataku przeciw drakonidom')
        self.assertEqual(texts['replace']['NOTIFICATIONS/EFFECT/TROPHY_LIZARD_SLAYER']['de'],
                         'Echsenschlächter: +20 % Angriff gegen Drakoniden')
        self.assertEqual(texts['replace']['ITEMS/NAMES/CONSUMABLES/INTERACTION_BOOSTER']['en'], 'Rain Charm')
        self.assertEqual(texts['replace']['UI/PANELS/COMBAT_END/FIGHT_DURATION']['pl'], 'Złote monety')   # the orens line
        # the lasting potions' and oils' names: the game's own terms, which hook.js looks up
        self.assertEqual(texts['alias']['NOTIFICATIONS/EFFECT/LASTING_POTION_THUNDERBOLT'], 'ITEMS/NAMES/POTIONS/POTION_THUNDERBOLT')
        self.assertEqual(texts['alias']['NOTIFICATIONS/EFFECT/LASTING_OIL_BASIC'], 'ITEMS/NAMES/OILS/OIL_BASIC')
        self.assertFalse(any('**' in term for term in texts['alias'].values()))
        self.assertEqual(texts['replace']['REVIVAL/OPEN_PACK_HEADER']['fr'], 'Voulez-vous ouvrir cet <nobr>objet :</nobr> <nobr>#0 ?</nobr>')
        for term, text in list(texts['replace'].items()) + list(texts['append'].items()):
            if isinstance(text, dict):
                self.assertTrue(all(text.values()), term)
        # the settings hook.js applies in the game (Revival); the oils multiply, so their descriptions stay
        self.assertEqual(texts['settings'], {'combat.oilsMultiply': 1, 'quests.collectingDistance': 100,
                                             'quests.collectingUntracked': 1, 'quests.intruderAllEndings': 1,
                                             'skills.reset': 1, 'xp.deflectsAsParries': 1, 'combat.quenPerfectParry': 1,
                                             'tasks.perfectParriesAsParries': 1, 'combat.nestSharedHealth': 1})
        self.assertFalse(any(k.startswith('ITEMS/DESCRIPTIONS/OILS/') for k in texts['append']))
        server.stop()
        server, c = self.task_server(self.kills(1), extra=self.world('vanilla', **{'spawns.wikiOccurrences': 0}))
        with urllib.request.urlopen(f'http://127.0.0.1:{server.http}/revival/texts', timeout=2) as response:
            texts = json.loads(response.read())
        self.assertFalse(any(k.startswith('MONSTERS/') for k in texts['replace']))
        self.assertNotIn('UI/PANELS/COMBAT_END/FIGHT_DURATION', texts['replace'])   # Vanilla fights pay no orens
        self.assertEqual(texts['alias'], {})   # nor do its potions last
        # the original sum of bonuses: each oil's description says what its bonus is a share of
        oils = ['BASIC', 'NECROPHAGE', 'OGROID', 'CURSED', 'RELICT', 'HYBRID', 'INSECTOID', 'DRACONID', 'SPECTER', 'ELEMENTAL', 'VAMPIRE']
        self.assertEqual(set(texts['append']), {'ITEMS/DESCRIPTIONS/OILS/OIL_' + oil for oil in oils})
        self.assertTrue(texts['append']['ITEMS/DESCRIPTIONS/OILS/OIL_BASIC']['en'].startswith("\nIts bonus is a share of the sword's base"))
        self.assertEqual(texts['settings'], {'combat.oilsMultiply': 0, 'quests.collectingDistance': 200,
                                             'quests.collectingUntracked': 0, 'quests.intruderAllEndings': 0,
                                             'skills.reset': 0, 'xp.deflectsAsParries': 0, 'combat.quenPerfectParry': 0,
                                             'tasks.perfectParriesAsParries': 0, 'combat.nestSharedHealth': 0})

    def test_the_blacksmiths_sharpening_raises_melee_damage(self):
        # s01_blacksmith (id 1), which his story graph adds for an hour: ImproveAttackPower (41), Tuning combat.blacksmithDamage
        for amount in (10, 25):
            with self.subTest(amount=amount):
                server = self.start(f'test-smith-{amount}', dict(self.RECONSTRUCTED, **self.world(**{'combat.blacksmithDamage': amount})))
                rows = self.static(server)['player_modifier_to_effect']
                self.assertEqual([(r['effect_id'], r['power']) for r in rows if r['item_id'] == 1], [(41, amount)])
                server.stop()

    def test_quen_absorbs_its_share_of_a_blow(self):
        # The game starts Quen's shield at nothing (Player.ShieldModifier 0, a blow passes 1 - it), so the Quen skill carries
        # ImproveQuenAbsorb (69, power / 100): Tuning skills.quenAbsorb, Revival 50, Vanilla 70.
        for preset, share in (('revival', 50), ('vanilla', 70)):
            with self.subTest(preset=preset):
                server = self.start('test-quen-' + preset, dict(self.RECONSTRUCTED, **self.world(preset)))
                data = self.static(server)
                quen = next(s['id'] for s in data['skills'] if s['slug'] == 'quen_sign')
                rows = [(r['effect_id'], r['power']) for r in data['skill_to_effect'] if r['item_id'] == quen]
                self.assertIn((69, share), rows)
                server.stop()

    def test_bestiary_tiers_follow_the_tuning(self):
        # Each tier's row carries the kills since the previous tier: Revival 3/25/100, Vanilla (before 1.2) 3/50/150.
        for preset, expected in (('revival', {1: 3, 2: 22, 3: 75}), ('vanilla', {1: 3, 2: 47, 3: 100})):
            server = self.start('test-' + preset, dict(self.RECONSTRUCTED, **self.world(preset)))
            rows = self.static(server)['monster_descriptions']
            self.assertEqual({r['level']: r['threshold'] for r in rows if r['monster_id'] == 1}, expected)   # the ghoul
            server.stop()


def load_tests(loader, tests, pattern):
    # Only this module's own tests: the base classes' tests run in their own modules.
    return unittest.TestSuite(RebalanceTests(name) for name in loader.getTestCaseNames(RebalanceTests)
                              if name in RebalanceTests.__dict__)


if __name__ == '__main__':
    unittest.main()
