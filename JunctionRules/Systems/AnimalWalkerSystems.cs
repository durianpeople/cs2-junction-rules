using UnityEngine.Scripting;

namespace JunctionRules.Systems
{
    // JR-T-052b (owner 19 Nov 2026): pets and animals on pedestrian lanes are treated like people, ONE rule, no animal variants
    // (Core/Walker.cs). Each class below is the person system itself, run for animals: same job, same settings, same counters,
    // its own per-walker state; the job reads the animal through the shared walker read (Systems/Walkers.cs). Registered after
    // the game's AnimalNavigationSystem (Mod.cs), in the people order: pass, G11, B2.

    /// <summary>The people pass (0.3.6) for animals: an animal held by a car standing on its crossing passes after the same wait.</summary>
    public sealed class AnimalPeoplePassSystem : PeoplePassSystem
    {
        protected override bool ForAnimals => true;

        [Preserve]
        public AnimalPeoplePassSystem() { }
    }

    /// <summary>G11 for animals: an animal gives way at an unmarked crossing like a person, at its own move speed.</summary>
    public sealed class AnimalUnmarkedCrossingSystem : UnmarkedCrossingSystem
    {
        protected override bool ForAnimals => true;

        [Preserve]
        public AnimalUnmarkedCrossingSystem() { }
    }

    /// <summary>B2 for animals: an animal keeps building accesses clear like a person (a pet follows its leader's place).</summary>
    public sealed class AnimalAccessClearSystem : AccessClearSystem
    {
        protected override bool ForAnimals => true;

        [Preserve]
        public AnimalAccessClearSystem() { }
    }
}
