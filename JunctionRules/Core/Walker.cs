using System.Runtime.CompilerServices;

namespace JunctionRules.Core
{
    /// <summary>
    /// JR-T-052b (owner rule 19 Nov 2026, "pets and animals are treated like pedestrians"): ONE rule for every walker on a
    /// pedestrian lane, no animal variants. Every Junction Rules people rule (people pass 0.3.6, G11 unmarked crossings, B1 / B2
    /// building accesses, the car side's zebra / exit-zebra / drive-up people tests, the why readout) applies to an animal on a
    /// pedestrian lane exactly as to a person; where people use their walk / run speed the animal uses its own move speed.
    ///
    /// Stock (Game.dll decompile, 13 Nov 2026): animals walk pedestrian lanes with their own components (AnimalCurrentLane =
    /// HumanCurrentLane's fields plus a next lane; AnimalNavigation = HumanNavigation with a 3D target direction;
    /// AnimalData.m_MoveSpeed / m_Acceleration in place of HumanData's walk / run speed and acceleration), are updated by
    /// AnimalNavigationSystem (after HumanNavigationSystem, SystemOrder 344-349; only on UpdateFrame 5 = pets, 9 = domesticated,
    /// 13 = wildlife) with the same CreatureTargetIterator crossing clamp as people (a Moving car covering the overlap holds
    /// the target at its near edge, blocker = that car, type Crossing), and register as lane objects of their pedestrian lane.
    /// A pet is a GroupMember following its human leader (AnimalNavigationSystem.GroupNavigationJob 146-226 copies the
    /// leader's lane and target into the pet's lane, keeping the pet's own position). CreatureUtils gives both kinds the same
    /// braking formulas (712-744). The car side already reads every Creature (people and animals) as a person.
    ///
    /// The game side reads both kinds through one helper (Systems/Walkers.cs: lane, prefab speeds, kind); the person systems
    /// run once after HumanNavigationSystem for people and once after AnimalNavigationSystem for animals, on the same code.
    /// This file holds the game-free part: the walker kind, its speeds and its name.
    ///
    /// Pure logic, Burst-compatible (static methods on plain values).
    /// </summary>
    public static class Walker
    {
        /// <summary>What walks the pedestrian lane.</summary>
        public enum Kind : byte
        {
            /// <summary>Not a walker (a vehicle, nothing, or an animal swimming / flying).</summary>
            None = 0,
            /// <summary>A person (Game.Creatures.Human).</summary>
            Person = 1,
            /// <summary>An animal on foot (Game.Creatures.Animal: pets, domesticated animals, wildlife on a lane).</summary>
            Animal = 2,
        }

        /// <summary>The walker's speeds and acceleration, in the shape of the game's HumanData (walk, run, acceleration).</summary>
        public struct Speeds
        {
            public float Walk;
            public float Run;
            public float Acceleration;
        }

        /// <summary>
        /// A person's speeds are their own HumanData; an animal walks and runs at its AnimalData.m_MoveSpeed (the speed the
        /// game gives it on a lane, AnimalNavigationSystem 556-575) with its own acceleration. One shape for every rule.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Speeds For(Kind kind, float humanWalk, float humanRun, float humanAcceleration, float animalMove, float animalAcceleration)
        {
            if (kind == Kind.Animal) return new Speeds { Walk = animalMove, Run = animalMove, Acceleration = animalAcceleration };
            if (kind == Kind.Person) return new Speeds { Walk = humanWalk, Run = humanRun, Acceleration = humanAcceleration };
            return default;
        }

        /// <summary>
        /// The walker kind from its components: a person, an animal on foot (not swimming / flying: those never use a
        /// pedestrian lane's crossings), else none.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Kind Classify(bool isHuman, bool isAnimal, bool swimmingOrFlying)
        {
            if (isHuman) return Kind.Person;
            if (isAnimal && !swimmingOrFlying) return Kind.Animal;
            return Kind.None;
        }

        /// <summary>The walker is someone the people rules hold, pass or count (a person or an animal on foot).</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool IsWalker(Kind kind) => kind == Kind.Person || kind == Kind.Animal;

        /// <summary>
        /// The people pass (0.3.6) hold for one walker update, the same for every kind: a walker (person or animal on foot)
        /// whose target the game's crossing clamp holds (blocker type Crossing) for a vehicle that stands
        /// (<see cref="PeoplePass.Standing"/>), not waiting at a signal and not on a connection. Its timer then runs and after
        /// the setting's wait the walker passes (PeoplePass.Due, PeoplePass.PastOverlap).
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool PassHeld(Kind kind, bool crossingBlocker, bool vehicleBlocker, bool signalOrConnection, bool vehicleStanding) =>
            IsWalker(kind) && crossingBlocker && vehicleBlocker && !signalOrConnection && vehicleStanding;

        /// <summary>Readout name: "person", "animal", "none".</summary>
        public static string Name(Kind kind) => kind == Kind.Person ? "person" : kind == Kind.Animal ? "animal" : "none";

        /// <summary>
        /// An animal's navigation target direction is 3D (AnimalNavigation.m_TargetDirection, float3), a person's 2D (xz). The
        /// people rules only ever clear it (a hold stops the walker at an edge, no facing). Written back: cleared when the rule
        /// cleared it, else the animal's own value unchanged (lossless round trip).
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool DirectionCleared(float ruleX, float ruleZ, float ownX, float ownZ) =>
            ruleX == 0f && ruleZ == 0f && (ownX != 0f || ownZ != 0f);
    }
}
