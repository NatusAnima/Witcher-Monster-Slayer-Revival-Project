"""Placement control API, using a disposable server, sidecar, profile and OSM geometry."""
import copy
import importlib.util
import json
from pathlib import Path
import sys
import threading
import time
import unittest
from http.server import ThreadingHTTPServer

import test_admin as admin
from test_prototype import I, Q, ROOT


class PlacementAdminTests(unittest.TestCase):
    setUp = admin.AdminTests.setUp
    restart = admin.AdminTests.restart
    request = admin.AdminTests.request
    profile = admin.AdminTests.profile

    def sidecar(self):
        folder=ROOT/'connection/map-road-fixture-01'
        if not folder.is_dir(): folder=Path(__file__).parent/'map-road-fixture-01'
        if not folder.is_dir(): self.fail('Packaged placement fixture modules are missing')
        sys.path.insert(0,str(folder))
        import playable_locations as pl
        import s2cells
        self.cell=s2cells.cell_of(10,20,pl.CELL_LEVEL)
        projection=pl.Projection(*s2cells.center(self.cell))
        ring=[projection.latlng(x,y) for x,y in [(-200,-200),(200,-200),(200,200),(-200,200)]]
        class Index:
            meta={'source_timestamp':'2026-01-01T00:00:00Z'}
            def covers(self,*args):return True
            def document(self,*args,clip=None):return {'elements':[dict(type='area',id=1,kind='forest',rings=[ring])]}
            def roads(self,*args):return []
        service=pl.PlayableLocations(Index(),self.world/'placement-policy.json',None,
            self.world/'nemeton-spots.json',self.world/'nemeton-pins.json')
        listener=ThreadingHTTPServer(('127.0.0.1',0),pl.make_handler(service))
        thread=threading.Thread(target=listener.serve_forever,daemon=True);thread.start()
        self.addCleanup(listener.server_close);self.addCleanup(listener.shutdown)
        self.restart(Playable__Url=f'http://127.0.0.1:{listener.server_port}')
        return service,projection

    def test_policy_preview_save_receipt_conflict_backup_and_old_day_replay(self):
        service,projection=self.sidecar()
        client,profile=self.profile('synthetic-placement')
        client.rpc(40,I(1)+Q(self.cell));client.rpc(78,I(0))
        before=(self.directory/'profiles'/(profile+'.json')).read_bytes()
        today=int(time.time()//86400)
        old=service.payload([self.cell],today)
        status,context=self.request('map/context?profile='+profile)
        self.assertEqual(status,200)
        self.assertTrue(context['features']);self.assertEqual(context['cells'][0]['id'],str(self.cell))
        self.assertFalse(context['preview'])
        initial=self.request('placement-policy')[1]
        self.assertEqual(initial['revision'],'missing');self.assertTrue(initial['enabled'])
        desired=copy.deepcopy(initial['document']);desired['maxPoints']=8
        lat,lng=projection.latlng(100,100)
        desired['preferred']=[dict(id='synthetic-preferred',lat=lat,lng=lng)]
        write=dict(revision=initial['revision'],document=desired)
        status,preview=self.request('placement-policy/preview?profile='+profile,'POST',write)
        self.assertEqual(status,200);self.assertTrue(preview['preview'])
        self.assertEqual(preview['epoch'],today+1)
        self.assertLessEqual(preview['cells'][0]['selected'],8)
        self.assertFalse((self.world/'placement-policy.json').exists())
        status,saved=self.request('placement-policy','PUT',write)
        self.assertEqual(status,200);self.assertEqual(saved['receipt']['outcome'],'applied')
        current=self.request('placement-policy')[1]
        self.assertEqual(current['revision'],saved['revision'])
        self.assertEqual(current['effective']['maxPoints'],24)
        self.assertEqual(current['scheduledEpoch'],today+1)
        self.assertEqual(self.request('placement-policy','PUT',write)[0],409)
        self.assertEqual(service.payload([self.cell],today),old)
        self.assertEqual((self.directory/'profiles'/(profile+'.json')).read_bytes(),before)
        status,backup=self.request('receipts/'+saved['receipt']['id']+'/backup')
        self.assertEqual(status,200);self.assertEqual(backup['previous']['document'],initial['document'])
        status,_=self.request('placement-policy','PUT',dict(revision=current['revision'],document=backup['previous']['document']))
        self.assertEqual(status,200)
        schedule=json.loads((self.world/'placement-policy.json').read_text())
        self.assertEqual(len(schedule['versions']),1)  # replace tomorrow, never append ambiguous dates
        self.assertEqual(service.payload([self.cell],today),old)

    def test_authorization_limits_unsafe_points_and_unavailable_service(self):
        self.assertEqual(self.request('placement-policy',auth=False)[0],403)
        self.assertEqual(self.request('placement-policy')[0],503)
        service,projection=self.sidecar()
        initial=self.request('placement-policy')[1]
        self.assertEqual(self.request('placement-policy','PUT',initial,origin=False)[0],403)
        for update in [dict(maxPoints=1000),dict(spacingMeters=1),
                       dict(preferred=[dict(id='unsafe',lat=10.5,lng=20.5)])]:
            value=copy.deepcopy(initial['document']);value.update(update)
            self.assertEqual(self.request('placement-policy','PUT',dict(revision='missing',document=value))[0],400)
        self.assertFalse((self.world/'placement-policy.json').exists())
        client,profile=self.profile('synthetic-empty-area')
        self.assertEqual(self.request('map/context?profile='+profile)[0],409)
        self.assertEqual(self.request('map/context?profile=p'+'0'*31)[0],404)

    def test_schedule_byte_budget_refuses_before_receipt_or_file_change(self):
        service,projection=self.sidecar()
        initial=self.request('placement-policy')[1]
        lat,lng=projection.latlng(100,100)
        desired=copy.deepcopy(initial['document'])
        desired['preferred']=[dict(id=('p'*44)+str(i),lat=lat,lng=lng) for i in range(64)]
        desired['exclusions']=[dict(id=('e'*44)+str(i),lat=11,lng=21,radiusMeters=10) for i in range(32)]
        versions=[]
        while True:
            next_versions=versions+[dict(fromEpoch=len(versions)+1,policy=desired)]
            raw=json.dumps(dict(schemaVersion=1,versions=next_versions),indent=2).encode()
            if len(raw)>1024*1024: break
            versions=next_versions
        self.assertLess(len(versions),128)
        path=self.world/'placement-policy.json'
        before=json.dumps(dict(schemaVersion=1,versions=versions),indent=2).encode();path.write_bytes(before)
        current=self.request('placement-policy')[1]
        self.assertEqual(current['status'],'ready')
        receipts=self.request('receipts')[1]
        self.assertEqual(self.request('placement-policy','PUT',dict(revision=current['revision'],document=desired))[0],409)
        self.assertEqual(path.read_bytes(),before)
        self.assertEqual(self.request('receipts')[1],receipts)
        self.assertEqual(self.request('placement-policy')[1]['status'],'ready')

    def test_bad_schedule_blocks_writes_and_reports_retained_good_policy(self):
        service,_=self.sidecar()
        initial=self.request('placement-policy')[1]
        write=dict(revision='missing',document=initial['document'])
        self.assertEqual(self.request('placement-policy','PUT',write)[0],200)
        current=self.request('placement-policy')[1]
        path=self.world/'placement-policy.json';good=path.read_bytes();path.write_text('{broken')
        bad=self.request('placement-policy')[1]
        self.assertEqual(bad['status'],'invalid-retaining-last-good')
        self.assertEqual(bad['revision'],current['revision'])
        self.assertEqual(self.request('placement-policy','PUT',dict(revision=current['revision'],document=current['document']))[0],409)
        self.assertEqual(path.read_text(),'{broken')
        path.write_bytes(good)
        self.assertEqual(self.request('placement-policy')[1]['status'],'ready')
    def test_nemeton_pin_moves_removes_and_restores_over_the_api_and_the_game_map(self):
        from test_prototype import PrototypeTests as Map
        self.assertEqual(self.request('nemeton-pins',auth=False)[0],403)
        service,projection=self.sidecar()
        client,profile=self.profile('synthetic-nemeton')
        import s2cells
        around=iter(s2cells.neighbors(self.cell)*2)
        def nests():
            # Another pair of cells each time: the game server shares an answer for the same cells for ten seconds.
            world=Map.locations_by_cell(client.rpc(40,I(2)+Q(self.cell)+Q(next(around))))
            places={place:at for rows in world['cells'].values() for place,at,_ in rows}
            mine=f'lab-{self.cell:016x}-'
            return [(n['instance'],places[n['place']]) for n in world['nests'] if n['place'].startswith(mine)]
        (instance,spot),=nests()
        initial=self.request('nemeton-pins')[1]
        self.assertEqual(initial,dict(revision='missing',document=dict(schemaVersion=1,pins=[],removed=[])))
        lat,lng=projection.latlng(73,-41)
        document=dict(schemaVersion=1,pins=[dict(id='pin-1',lat=lat,lng=lng)],removed=[])
        write=dict(revision='missing',document=document)
        self.assertEqual(self.request('nemeton-pins','PUT',write,origin=False)[0],403)
        status,saved=self.request('nemeton-pins','PUT',write)
        self.assertEqual(status,200);self.assertEqual(saved['receipt']['outcome'],'applied')
        self.assertEqual(saved['receipt']['action'],'nemeton-pins')
        current=self.request('nemeton-pins')[1]
        self.assertEqual(current['revision'],saved['revision'])
        self.assertEqual(current['document']['pins'][0]['cell'],str(self.cell))
        self.assertEqual(self.request('nemeton-pins','PUT',write)[0],409)
        (moved,at),=nests()
        self.assertEqual(moved,instance)   # the same nemeton of the day: a clear made today still counts
        self.assertAlmostEqual(at[0],lat,places=4);self.assertAlmostEqual(at[1],lng,places=4)
        # Two pins in a cell are refused with nothing written.
        near=projection.latlng(90,-41)
        crowded=dict(revision=current['revision'],document=dict(schemaVersion=1,removed=[],
            pins=current['document']['pins']+[dict(id='pin-2',lat=near[0],lng=near[1])]))
        receipts=self.request('receipts')[1]
        self.assertEqual(self.request('nemeton-pins','PUT',crowded)[0],400)
        self.assertEqual(self.request('receipts')[1],receipts)
        # Remove it, then read the copy from before the removal and put it back.
        status,gone=self.request('nemeton-pins','PUT',dict(revision=current['revision'],
            document=dict(schemaVersion=1,pins=[],removed=[str(self.cell)])))
        self.assertEqual(status,200)
        self.assertEqual(nests(),[])
        status,backup=self.request('receipts/'+gone['receipt']['id']+'/backup')
        self.assertEqual(status,200);self.assertEqual(backup['previous']['document'],current['document'])
        status,_=self.request('nemeton-pins','PUT',dict(revision=gone['revision'],document=backup['previous']['document']))
        self.assertEqual(status,200)
        # The first placement has a copy too: the empty document.
        self.assertEqual(self.request('receipts/'+saved['receipt']['id']+'/backup')[1]['previous']['document'],initial['document'])
        # A restarted server keeps it.
        self.restart()
        client,profile=self.profile('synthetic-nemeton')
        (_,at),=nests()
        self.assertAlmostEqual(at[0],lat,places=4)

    def test_blacksmith_moves_for_one_profile_from_the_dashboard(self):
        from test_prototype import PrototypeTests as Map
        import s2cells
        service,projection=self.sidecar()
        client,profile=self.profile('synthetic-smith')
        client.rpc(3)
        self.server.stop()
        path=self.directory/'profiles'/(profile+'.json')
        saved=json.loads(path.read_text());saved['QuestStage'],saved['Facts']='jv_done',{'100':4,'53':4,'1000':1,'1001':1,'1003':1};path.write_text(json.dumps(saved))
        self.restart()
        client,profile=self.profile('synthetic-smith')
        route='profiles/'+profile+'/blacksmith'
        self.assertEqual(self.request(route,auth=False)[0],403)
        status,before=self.request(route)
        self.assertEqual(status,200);self.assertIsNone(before['place']);self.assertFalse(before['discovered'])
        self.assertEqual(self.request(route,'POST',dict(lat=91,lng=20))[0],400)
        lat,lng=projection.latlng(55,-44)
        self.assertEqual(self.request(route,'POST',dict(lat=lat,lng=lng),origin=False)[0],403)
        status,moved=self.request(route,'POST',dict(lat=lat,lng=lng))
        self.assertEqual(status,200);self.assertEqual(moved['receipt']['action'],'profile-blacksmith')
        self.assertEqual(moved['receipt']['outcome'],'applied')
        status,after=self.request(route)
        self.assertAlmostEqual(after['place']['lat'],lat,places=5);self.assertTrue(after['discovered'])
        client.rpc(88,I(1)+Q(self.cell))
        world=Map.locations_by_cell(client.rpc(40,I(1)+Q(self.cell)))
        giver,=[g for g in world['quests'] if g['node']==after['node']]
        at={name:point for rows in world['cells'].values() for name,point,_ in rows}[giver['place']]
        self.assertAlmostEqual(at[0],lat,places=4);self.assertAlmostEqual(at[1],lng,places=4)
        # Only he has a place from this; the other givers chose their own, and a second profile has none.
        other,other_id=self.profile('synthetic-smith-other')
        self.assertIsNone(self.request('profiles/'+other_id+'/blacksmith')[1]['place'])
        self.assertEqual(self.request('receipts/'+moved['receipt']['id']+'/backup')[0],409)

    def test_the_map_places_a_monster_a_herb_a_nemeton_line_up_and_a_quest_marker(self):
        # 0.5.1: the map's menu puts things at a tapped spot (a field report: moving a nemeton seemed to do nothing).
        from test_prototype import PrototypeTests as Map, SPECIES_BY_ID, Reader
        import s2cells
        service,projection=self.sidecar()
        client,profile=self.profile('synthetic-place')
        client.rpc(3)
        self.server.stop()
        path=self.directory/'profiles'/(profile+'.json')
        saved=json.loads(path.read_text());saved['QuestStage'],saved['Facts']='jv_done',{'100':4,'53':4,'1000':1,'1001':1,'1003':1};path.write_text(json.dumps(saved))
        self.restart()
        client,profile=self.profile('synthetic-place')
        route='profiles/'+profile+'/place'
        lat,lng=projection.latlng(40,40)
        monster=dict(kind='monster',what=27,lat=lat,lng=lng)
        self.assertEqual(self.request(route,'POST',monster)[0],404)   # it pays like any monster: only with the debug tools
        self.restart(Admin__DebugTools='true')
        client,profile=self.profile('synthetic-place')
        self.assertEqual(self.request(route,'POST',dict(monster,what=999999))[0],400)
        status,placed=self.request(route,'POST',monster)
        self.assertEqual(status,200);self.assertEqual(placed['receipt']['action'],'profile-place-monster')
        bush_at=projection.latlng(-40,40)
        self.assertEqual(self.request(route,'POST',dict(kind='herb',what=3,lat=bush_at[0],lng=bush_at[1]))[0],200)
        around=iter(s2cells.neighbors(self.cell)*4)
        def world():
            # Another pair of cells each time: the game server shares an answer for the same cells for ten seconds.
            w=Map.locations_by_cell(client.rpc(40,I(2)+Q(self.cell)+Q(next(around))))
            return w,{place:at for rows in w['cells'].values() for place,at,_ in rows}
        w,places=world()
        beast,=[m for m in w['monsters'] if m['place'].startswith('lab-placed-')]
        bush,=[h for h in w['herbs'] if h['place'].startswith('lab-placed-')]
        self.assertEqual((beast['monster'],bush['herb']),(27,3))
        self.assertAlmostEqual(places[beast['place']][0],lat,places=4);self.assertAlmostEqual(places[bush['place']][1],bush_at[1],places=4)
        # Beaten and picked: gone for good.
        self.assertEqual(client.rpc(41,Q(beast['instance'])),b'\1')
        client.rpc(8,b'\1'+I(13)+I(0)*13+b'\0')
        self.assertEqual(Reader(client.rpc(19,Q(bush['instance']))).byte(),1)
        w,_=world()
        self.assertEqual([m for m in w['monsters'] if m['place'].startswith('lab-placed-')],[])
        self.assertEqual([h for h in w['herbs'] if h['place'].startswith('lab-placed-')],[])
        # A nemeton with its line-up chosen: the specters' (a family of the old classes too).
        current=self.request('nemeton-pins')[1]
        at=projection.latlng(-60,-60)
        pins=dict(schemaVersion=1,pins=[dict(id='pin-1',lat=at[0],lng=at[1],template='pack',family=7)],removed=[])
        self.assertEqual(self.request('nemeton-pins','PUT',dict(revision=current['revision'],document=dict(pins,pins=[dict(pins['pins'][0],template='boss')])))[0],400)
        self.assertEqual(self.request('nemeton-pins','PUT',dict(revision=current['revision'],document=pins))[0],200)
        self.assertEqual(self.request('nemeton-pins')[1]['document']['pins'][0]['family'],7)
        w,_=world()
        nest,=[n for n in w['nests'] if n['place'].startswith(f'lab-{self.cell:016x}-')]
        self.assertEqual(SPECIES_BY_ID[nest['boss']]['family'],7)
        # A quest marker: one of those on offer, at the tapped spot.
        quests=self.request('profiles/'+profile+'/quest-places')[1]
        self.assertTrue(quests);self.assertTrue(all(q['quest'] for q in quests))
        spot=projection.latlng(70,-20)
        self.assertEqual(self.request('profiles/'+profile+'/quest-place','POST',dict(key='nothing',lat=spot[0],lng=spot[1]))[0],409)
        status,moved=self.request('profiles/'+profile+'/quest-place','POST',dict(key=quests[0]['key'],lat=spot[0],lng=spot[1]))
        self.assertEqual(status,200);self.assertEqual(moved['receipt']['outcome'],'applied')
        place=next(q for q in self.request('profiles/'+profile+'/quest-places')[1] if q['key']==quests[0]['key'])['place']
        self.assertAlmostEqual(place['lat'],spot[0],places=5)

if __name__=='__main__':unittest.main()
