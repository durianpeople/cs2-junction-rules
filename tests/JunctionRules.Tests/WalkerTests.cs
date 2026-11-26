using System;
using System.IO;
using System.Linq;
using JunctionRules.Core;

namespace JunctionRules.Tests
{
    /// <summary>
    /// JR-T-052b (owner 19 Nov 2026): pets and animals on pedestrian lanes are treated like people, one rule, no animal
    /// variants (Core/Walker.cs, Systems/Walkers.cs). Core reads per rule, the dog-on-a-zebra pass scene, repo checks.
    /// </summary>
    internal static partial class Program
    {
        // A dog (pet) and a person, prefab numbers as the game's prefabs give them (AnimalData move speed / acceleration,
        // HumanData walk / run / acceleration); the values only need to differ, the rules must not care which kind it is.
        private const float DogMove = 4.2f, DogAccel = 6f;
        private const float HumanWalk = 1.4f, HumanRun = 3.5f, HumanAccel = 5f;

        private static Walker.Speeds DogSpeeds() => Walker.For(Walker.Kind.Animal, 0f, 0f, 0f, DogMove, DogAccel);
        private static Walker.Speeds PersonSpeeds() => Walker.For(Walker.Kind.Person, HumanWalk, HumanRun, HumanAccel, 0f, 0f);

        private static void WalkerCoreTests()
        {
            // Kind.
            Check(Walker.Classify(true, false, false) == Walker.Kind.Person, "a Human is a person");
            Check(Walker.Classify(false, true, false) == Walker.Kind.Animal, "an Animal on foot is an animal walker");
            Check(Walker.Classify(false, true, true) == Walker.Kind.None, "an animal swimming / flying is no walker (never on a crossing)");
            Check(Walker.Classify(false, false, false) == Walker.Kind.None, "neither (a vehicle, nothing): no walker");
            Check(Walker.IsWalker(Walker.Kind.Person) && Walker.IsWalker(Walker.Kind.Animal) && !Walker.IsWalker(Walker.Kind.None), "people and animals are walkers, one test");
            Check(Walker.Name(Walker.Kind.Animal) == "animal" && Walker.Name(Walker.Kind.Person) == "person" && Walker.Name(Walker.Kind.None) == "none", "readout names");

            // Speeds: the animal's own move speed where people use walk / run speed, its own acceleration.
            Walker.Speeds d = DogSpeeds(), p = PersonSpeeds();
            Check(d.Walk == DogMove && d.Run == DogMove && d.Acceleration == DogAccel, "animal: walk = run = move speed, own acceleration");
            Check(p.Walk == HumanWalk && p.Run == HumanRun && p.Acceleration == HumanAccel, "person: own HumanData unchanged");
            Check(Walker.For(Walker.Kind.None, 1f, 2f, 3f, 4f, 5f).Walk == 0f, "no walker: zeros (no prefab data)");

            // Lossless navigation direction round trip (animal float3 <-> person float2).
            Check(Walker.DirectionCleared(0f, 0f, 0.6f, -0.8f), "a hold cleared the direction: cleared on the animal too");
            Check(!Walker.DirectionCleared(0.6f, -0.8f, 0.6f, -0.8f), "untouched: the animal keeps its own 3D direction");
            Check(!Walker.DirectionCleared(0f, 0f, 0f, 0f), "already zero: nothing to write");

            // The people pass hold is the same rule for every walker kind.
            foreach (Walker.Kind k in new[] { Walker.Kind.Person, Walker.Kind.Animal })
            {
                string n = Walker.Name(k);
                Check(Walker.PassHeld(k, true, true, false, true), n + ": held by a standing car at its crossing");
                Check(!Walker.PassHeld(k, true, true, false, false), n + ": moving car: waits as in the game");
                Check(!Walker.PassHeld(k, false, true, false, true), n + ": blocker not at a crossing (queue): not the pass");
                Check(!Walker.PassHeld(k, true, false, false, true), n + ": blocker not a vehicle: not the pass");
                Check(!Walker.PassHeld(k, true, true, true, true), n + ": waiting at a walk signal / on a connection: never passed");
            }
            Check(!Walker.PassHeld(Walker.Kind.None, true, true, false, true), "no walker (swimming / flying animal): never passed");
        }

        /// <summary>The animal reads per rule: each rule given a dog's numbers decides as for a person with those numbers.</summary>
        private static void WalkerRuleTests()
        {
            Walker.Speeds dog = DogSpeeds(), person = PersonSpeeds();

            // G11 (unmarked crossing): the crossing speed is the run speed (the game makes walkers run on an Unsafe crosswalk);
            // an animal's is its move speed. A dog 6 m from the far edge: 6 / 4.2 s; a car 20 m out at 8 m/s, braking 5 m.
            float dogSpeed = UnmarkedCrossing.PersonSpeed(dog.Run, dog.Walk);
            Check(dogSpeed == DogMove, "G11: an animal crosses at its move speed");
            Check(UnmarkedCrossing.PersonSpeed(person.Run, person.Walk) == HumanRun, "G11: a person at their run speed (unchanged)");
            float dogClear = UnmarkedCrossing.ClearTime(6f, dogSpeed);
            Check(Math.Abs(dogClear - 6f / DogMove) < 1e-5, "G11: animal clear time from its own speed");
            Check(UnmarkedCrossing.CarBlocks(20f, 8f, 5f, dogClear) == UnmarkedCrossing.CarBlocks(20f, 8f, 5f, UnmarkedCrossing.ClearTime(6f, DogMove)),
                "G11: the car gap test is the person test with the animal's time");
            Check(UnmarkedCrossing.PersonSpeed(0.2f, 0.2f) == UnmarkedCrossing.MinPersonSpeed, "G11: a very slow animal gets the people floor (0.5 m/s), as a slow person");
            Check(UnmarkedCrossing.CarBlocks(20f, 8f, 5f, UnmarkedCrossing.ClearTime(6f, UnmarkedCrossing.PersonSpeed(0.2f, 0.2f))), "G11: a slow animal is held for a car a fast one may beat");

            // B2 (building accesses): clear time at walk speed; an animal's walk speed is its move speed.
            float b2Dog = AccessClear.ClearTime(10f, 12f, 15f, true, dog.Walk);
            Check(Math.Abs(b2Dog - 5f / DogMove) < 1e-5, "B2: an animal's clear time over the access at its move speed");
            Check(Math.Abs(AccessClear.ClearTime(10f, 12f, 15f, true, person.Walk) - 5f / HumanWalk) < 1e-5, "B2: a person's at their walk speed (unchanged)");

            // Car side (zebra / exit zebra / drive-up / G23 / B1): every Creature is a person there, animals included
            // (the systems pass Creature.HasComponent; the game's CheckPedestrian is called for every Creature too).
            Check(ExitZebraWait.Person(true, true, 0f, true, false, true) == ExitZebraWait.Stationary, "exit zebra: a standing animal (a Creature) on the car's way blocks like a person");
            Check(ExitZebraWait.Person(true, true, 1.5f * 1.5f, true, false, true) == ExitZebraWait.Moving, "exit zebra: a walking animal is a walking person");
            Check(ExitZebraWait.Person(false, true, 0f, true, false, true) == ExitZebraWait.None, "exit zebra: a non-creature is not");
            Check(ZebraDriveUp.PeopleStanding(ExitZebraWait.Person(true, true, 0f, true, false, true)), "drive-up: a standing animal on the zebra = people standing (no drive-up past it)");

            // Why readout names the animal.
            Check(WhyRules.KindId(WhyKind.Animal) == "animal" && (byte)WhyKind.Animal == 6, "why: blocker kind 'animal' (id 6, existing ids unchanged)");
            Check(WhyRules.KindId(WhyKind.Person) == "person" && (byte)WhyKind.Gone == 5, "why: person and older ids unchanged");
            var s = WhyS(3, WhyRule.JrNeverPushPeople, WhyBlk, 12);
            s.BlockerKind = WhyKind.Animal;
            s.BlockerX = 566f;
            s.BlockerZ = 374f;
            string line = WhyBook.Line(s);
            Check(line.Contains("blocker Entity(878118:1) animal at (566.0, 374.0)"), "why line: 'animal' with its position: " + line);
            var book = new WhyBook();
            book.Track(WhyCar, "selection");
            book.Observe(s, 0);
            Check(Json.TryParse(book.Json("1.6.2", null), out JsonValue v, out _) && v.Get("current").Get("blocker").Get("kind").String == "animal"
                  && v.Get("current").Get("blocker").Get("position").Get("x").Number == 566, "why JSON: blocker kind 'animal' with position");
        }

        /// <summary>
        /// The owner's case (JR-T-052b_pets_zebra.png): two dogs and their owner on a zebra beside a car that stands on it. The
        /// game's crossing clamp holds each walker at the near edge of the car's overlap (blocker = the car, type Crossing). With
        /// the people pass every walker, dog or person, passes after the same wait and lands at the same far edge.
        /// </summary>
        private static void WalkerDogZebraSceneTests()
        {
            // The zebra's pedestrian lane (curve deltas): the standing car's lane crosses it over [0.40, 0.55]; the car covers it.
            float ovS = 102f / 255f, ovE = 140f / 255f;
            float carX = 0.30f, carY = 0.70f;   // the car's span on its own lane, over the overlap there [0.45, 0.60]
            bool carOn = PeoplePass.Covers(carX, carY, 0.45f, 0.60f);
            Check(carOn, "scene: the car stands over the zebra overlap");
            bool standing = PeoplePass.Standing(true, 0f);
            uint start = 5000u;
            float seconds = PeoplePass.DefaultSeconds;
            float[] result = new float[2];
            Walker.Kind[] kinds = { Walker.Kind.Person, Walker.Kind.Animal };
            for (int w = 0; w < kinds.Length; w++)
            {
                Walker.Kind k = kinds[w];
                float x = ovS, y = 1f;   // clamped at the near edge by the game, walking on to the far kerb
                // the walker's updates (every 16 frames), held by the standing car on the crossing
                uint frame = start;
                bool passed = false;
                for (int u = 0; u < 20 && !passed; u++, frame += 16)
                {
                    if (!Walker.PassHeld(k, true, true, false, standing)) break;
                    if (!PeoplePass.Due(start, frame, seconds)) continue;
                    if (PeoplePass.PastOverlap(x, y, ovS, ovE, out float nx)) { x = nx; passed = true; }
                }
                Check(passed, Walker.Name(k) + " on the zebra beside the standing car passes");
                result[w] = x;
            }
            Check(result[0] == result[1] && result[1] == ovE, "the dog passes exactly like the person: same far edge");
            // timing: neither passes before the wait (2 s = 120 frames; updates at +0, +16, ... +128)
            Check(!PeoplePass.Due(start, start + 112, seconds) && PeoplePass.Due(start, start + 128, seconds), "same 2 s wait for the dog as for a person");
            // a dog whose car moves off is not passed (the car is no longer standing: the game's clamp, as for people)
            Check(!Walker.PassHeld(Walker.Kind.Animal, true, true, false, PeoplePass.Standing(true, 2f * 2f)), "car moving off: the dog waits as a person would");
        }

        private static void WalkerRepoTests()
        {
            string root = RepoRoot();
            string sys = Path.Combine(root, "JunctionRules", "Systems");
            string mod = File.ReadAllText(Path.Combine(root, "JunctionRules", "Mod.cs"));
            string pass = File.ReadAllText(Path.Combine(sys, "PeoplePassSystem.cs"));
            string g11 = File.ReadAllText(Path.Combine(sys, "UnmarkedCrossingSystem.cs"));
            string b2 = T59Flat(File.ReadAllText(Path.Combine(sys, "AccessClearSystem.cs")));
            string walkers = File.ReadAllText(Path.Combine(sys, "Walkers.cs"));
            string animals = File.ReadAllText(Path.Combine(sys, "AnimalWalkerSystems.cs"));

            // Registration: after the game's AnimalNavigationSystem (an animal's target is set there), people order kept.
            int a1 = mod.IndexOf("UpdateAfter<AnimalPeoplePassSystem, AnimalNavigationSystem>", StringComparison.Ordinal);
            int a2 = mod.IndexOf("UpdateAfter<AnimalUnmarkedCrossingSystem, AnimalNavigationSystem>", StringComparison.Ordinal);
            int a3 = mod.IndexOf("UpdateAfter<AnimalAccessClearSystem, AnimalNavigationSystem>", StringComparison.Ordinal);
            Check(a1 > 0 && a1 < a2 && a2 < a3, "animal systems registered after AnimalNavigationSystem: pass, G11, B2 (B2 defers to the pass)");
            int gate = mod.LastIndexOf("if (Gate.CopyAllowed)", a1, StringComparison.Ordinal);
            Check(gate > mod.IndexOf("JR-T-052b BEGIN", StringComparison.Ordinal), "animal systems behind the version gate, like the people systems");
            Check(mod.Contains("updateSystem.UpdateAfter<PeoplePassSystem, HumanNavigationSystem>(SystemUpdatePhase.GameSimulation);")
                && mod.Contains("updateSystem.UpdateAfter<AccessClearSystem, HumanNavigationSystem>(SystemUpdatePhase.GameSimulation);"), "people systems unchanged");

            // One rule: each animal system is the person system itself (same job), switched by ForAnimals.
            Check(animals.Contains("class AnimalPeoplePassSystem : PeoplePassSystem") && animals.Contains("class AnimalUnmarkedCrossingSystem : UnmarkedCrossingSystem")
                && animals.Contains("class AnimalAccessClearSystem : AccessClearSystem") && animals.Split("protected override bool ForAnimals => true;").Length - 1 == 3,
                "animal systems = the person systems with ForAnimals (no animal variant of any rule)");
            foreach (var (name, src) in new[] { ("people pass", pass), ("G11", g11), ("B2", b2) })
            {
                // JR-T-062: B2 reads the slice through read-only handles and writes the changed walkers back through lookups
                bool b2Lookups = name == "B2";
                Check(src.Contains("protected virtual bool ForAnimals => false;") && src.Contains(b2Lookups ? "ComponentType.ReadOnly<AnimalCurrentLane>()" : "ComponentType.ReadWrite<AnimalCurrentLane>()"), name + ": animal query when ForAnimals");
                Check(src.Contains("Walkers.Lanes(chunk, ref m_CurrentLaneType, ref m_AnimalLaneType, out NativeArray<AnimalCurrentLane>"), name + ": chunk lanes through the shared walker read");
                Check(b2Lookups ? src.Contains("Walkers.Apply(ref al, aw.Lane);") && src.Contains("Walkers.Apply(ref an, navs[aw.Slot]);") : src.Contains("Walkers.WriteBack("), name + ": animal changes written back");
                string noWrite = b2Lookups ? src.Replace("ComponentLookup<HumanCurrentLane> m_LaneW;", "").Replace("m_LaneW = GetComponentLookup<HumanCurrentLane>(false),", "") : src;
                Check(!noWrite.Contains("ComponentLookup<HumanData>") && !noWrite.Contains("ComponentLookup<Human>") && !noWrite.Contains("ComponentLookup<HumanCurrentLane>"),
                    name + ": no person-only lookup left (walkers read through Systems/Walkers.cs; B2's only one is its write-back)");
            }
            Check(g11.Contains("HumanData hd = m_Walkers.Data(prefab.m_Prefab);") && g11.Split("m_Walkers.Data(prefab.m_Prefab)").Length - 1 == 2, "G11: speeds and braking from the walker data (both reads)");
            Check(b2.Contains("HumanData hd = m_Walkers.Data(prefab.m_Prefab);") && b2.Contains("!m_Walkers.IsWalker(o)") && b2.Contains("!m_Walkers.IsWalker(b.m_Blocker)")
                && b2.Contains("m_Walkers.HasLane(group[k].m_Creature)") && b2.Contains("m_Walkers.TryLane(leader, out HumanCurrentLane ll)"),
                "B2: speeds, other waiters, queue blocker, group followers and leader all through the walker read");
            Check(pass.Contains("Walker.PassHeld(m_Kind,") && pass.Contains("if (!ForAnimals) h = ScheduleBicycles("), "people pass: one hold rule for both kinds; cyclists only once");
            Check(g11.Contains("if (!ForAnimals)") && g11.IndexOf("DrainLog(frame, on)", StringComparison.Ordinal) > g11.IndexOf("if (!ForAnimals)", StringComparison.Ordinal), "G11: one trace drain");
            Check(b2.Contains("if (!ForAnimals) LogInterval(frame);") && b2.Split("lock (s_CountsLock)").Length - 1 == 3 && b2.Contains("if (--s_CountsUsers <= 0)"),
                "B2: one log line, shared counters freed by the last user under the same lock");
            Check(pass.Contains("if (--s_CountsUsers <= 0)"), "people pass: shared counters freed by the last user");
            Check(walkers.Contains("CreatureLaneFlags.Swimming | CreatureLaneFlags.Flying") && walkers.Contains("if (!OnFoot(animals[i].m_Flags)) h.m_Lane = Entity.Null;")
                && walkers.Contains("if (!OnFoot(a.m_Flags)) continue;"), "walker read: swimming / flying animals shown without a lane and never written back");
            Check(walkers.Contains("m_NextLane") == false && walkers.Contains("a.m_CurvePosition = h.m_CurvePosition;"), "walker read: animal-only fields (next lane) kept, person fields copied");

            // Car side reads every Creature (people and animals) as a person: no person-only read there.
            foreach (string f in Directory.GetFiles(Path.Combine(root, "JunctionRules", "Stage2"), "*.cs").Concat(Directory.GetFiles(Path.Combine(root, "JunctionRules", "Vanilla"), "*.cs")))
            {
                string t = File.ReadAllText(f);
                bool okFile = Path.GetFileName(f) == "JRStage2Bridge.cs" || (!t.Contains("ComponentLookup<Human>") && !t.Contains("ComponentLookup<HumanCurrentLane>") && !t.Contains("HasComponent<Game.Creatures.Human>"));
                Check(okFile, "car side has no person-only read: " + Path.GetFileName(f));
            }
            string why = File.ReadAllText(Path.Combine(root, "JunctionRules", "Stage2", "JRStage2BridgeWhy.cs"));
            int ia = why.IndexOf("HasComponent<Game.Creatures.Animal>(e)) s.BlockerKind = WhyKind.Animal", StringComparison.Ordinal);
            Check(ia > 0 && ia < why.IndexOf("HasComponent<Game.Creatures.Creature>(e)) s.BlockerKind = WhyKind.Person", StringComparison.Ordinal), "why: an animal blocker is named 'animal' (tested before Creature)");
            string bridge = File.ReadAllText(Path.Combine(root, "JunctionRules", "Stage2", "JRStage2Bridge.cs"));
            Check(bridge.Contains("HasComponent<Game.Creatures.AnimalCurrentLane>(e)") && bridge.Contains("\" [animal\""), "blocker detail text names an animal on its lane");
        }
    }
}
