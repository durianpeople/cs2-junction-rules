using System;

namespace JunctionRules.Core
{
    // 1.10.0 (JR-T-066b; owner clarification 28 Nov 2026): "when a junction cannot get a box, the tool still highlights it
    // on hover and shows the reason in the tooltip in plain words (e.g. 'No box here: too tight against the kerb'); it must
    // not act as if the junction is not there. Clicking it does nothing." This maps the tool's refusal reason (a target's
    // Why: Core/BoxSelection's selection reasons, or BoxCommand.NoShapePrefix + the shape solver's Failure) to one short
    // tooltip line with no internals (no metres, coordinates, arm numbers or code words). First matching rule wins; the
    // shape rules are tested in order from the most specific. Pure, unit-tested (tests/JunctionRules.Tests/JrT066bTests.cs).

    public static class BoxReasonText
    {
        public const string Prefix = "No box here: ";

        /// <summary>Unknown reason: still a plain sentence, never the raw text.</summary>
        public const string Fallback = Prefix + "the box does not fit this spot";

        /// <summary>The head of StraightBox's "no box at any corner" failure (Core/StraightBox.cs Solve).</summary>
        /// <summary>1.9.1 (JR-T-066c F3): the highway refusal, after Prefix.</summary>
        public const string HighwayText = "yellow boxes aren't used on highways";

        public const string CornerHead = "no box (would cover pavement / a marking or leave a conflict point outside): ";

        // (needle, plain text). Case-insensitive substring of the reason; first hit wins.
        private static readonly (string Needle, string Text)[] s_Rules =
        {
            // selection reasons (Core/BoxSelection.JunctionOk / ExitOk)
            ("not a road node", "not a road junction"),
            ("asset's own", "part of a building's own roads"),
            ("inside a building's own", "part of a building's own roads"),
            ("roads of two different buildings", "part of a building's own roads"),
            ("on a road inside a building's own site", "the exit is on a building's own road"),
            ("dead end", "a dead end, not a junction"),
            ("no road arms", "not a road junction"),
            ("path joining a road", "a path meets the road here, not a junction"),
            ("mid-road node", "a bend in one road, not a junction"),
            // 1.9.1 (JR-T-066c F3): plain words, not the bare word "highway"
            ("exit on a highway", HighwayText),
            ("highway", HighwayText),
            ("exit road not at ground level", "not at ground level"),
            ("not at ground level", "not at ground level"),
            ("roundabout", "a roundabout (the box would cover the island)"),
            ("level crossing", "a level crossing"),
            ("not a building", "not a junction or a building exit"),
            ("part of another building", "pick the main building"),
            // 1.9.1 (JR-T-066c F2): Core/BuildingAccess.Targets says "no real car exit or entrance ..."
            ("no real car exit", "the building has no car exit"),
            ("no car exit", "the building has no car exit"),
            ("exit is not on a road", "the exit is not on a road"),
            ("stands on the road", "the building stands on the road"),
            ("exit is inside a junction", "the exit is inside a junction (box the junction)"),
            ("exit boxes", "the building already has all the exit boxes it can take"),
            ("gone", "it is gone"),
            // shape reasons (Core/StraightBox, Core/CarriagewayOutline, Core/EntranceBox, Boxes/BoxShapes)
            ("nearer the kerb than", "too tight against the kerb"),
            ("kerb clearance line", "too tight against the kerb"),
            ("nearer a kerb than", "too tight against the kerb"),
            ("zebra", "too tight against a crossing or stop line"),
            ("stop / give-way", "too tight against a crossing or stop line"),
            ("marking", "too tight against the road markings"),
            ("conflict point", "the box cannot cover where the traffic crosses"),
            ("inward notch", "the kerbs leave no clean box shape"),
            ("median", "a median or island is in the way"),
            ("island", "a median or island is in the way"),
            ("collapsed", "too small for a box"),
            ("area under", "too small for a box"),
            ("under 0.5 m wide", "too narrow for a box"),
            ("narrower than", "too narrow for a box"),
            ("shorter than 1 m", "too short for a box"),
            ("crosses itself", "the road bends too sharply for a box"),
            ("bends too sharply", "the road bends too sharply for a box"),
            ("pavement", "the box would cover the pavement"),
            ("no road at the exit", "the exit is not on a road"),
            ("non-finite", "the road data here cannot be read"),
            ("no composition width", "the road data here cannot be read"),
            ("edge composition", "the road data here cannot be read"),
        };

        // Selection reasons that mean "this is not a junction / exit at all": no highlight, no tooltip (hovering any road
        // would otherwise show one at every mid-road node).
        // 1.9.1 (JR-T-066c F2): a building with no real car access (Core/BuildingAccess.Targets, Core/BoxSelection.ExitOk,
        // Core/BuildingExit) is no exit target either: nothing shows on hover (it used to get a red marker).
        private static readonly string[] s_NotATarget = { "not a road node", "dead end", "no road arms", "path joining a road", "mid-road node", "not a building", "gone", "no real car exit", "no car exit" };

        /// <summary>
        /// Whether the tool highlights the hovered refused target and shows For(why) (owner 28 Nov 2026: a junction that
        /// cannot get a box still shows). True for every shape failure (BoxCommand.NoShapePrefix) and for selection
        /// reasons of real junctions / exits (roundabout, highway, level crossing, ...); false when the hovered thing is
        /// not a junction or exit at all (dead end, mid-road node, path, not a road node, not a building, gone, a building
        /// with no real car access: JR-T-066c F2).
        /// </summary>
        public static bool ShowOnHover(string why)
        {
            if (string.IsNullOrEmpty(why)) return false;
            if (why.StartsWith(BoxCommand.NoShapePrefix, StringComparison.Ordinal)) return true;
            foreach (string n in s_NotATarget)
                if (why.IndexOf(n, StringComparison.OrdinalIgnoreCase) >= 0) return false;
            return true;
        }

        /// <summary>
        /// The tooltip line for a refusal reason: "No box here: " + plain words. Null / empty reason = Fallback.
        /// The shape-failure prefix (BoxCommand.NoShapePrefix) is ignored for matching.
        /// </summary>
        public static string For(string why)
        {
            if (string.IsNullOrEmpty(why)) return Fallback;
            string w = why.StartsWith(BoxCommand.NoShapePrefix, StringComparison.Ordinal) ? why.Substring(BoxCommand.NoShapePrefix.Length) : why;
            // StraightBox's corner-summary head names pavement, markings and conflict points all at once: match the corner
            // reasons after it, not the head
            bool corners = w.StartsWith(CornerHead, StringComparison.Ordinal);
            if (corners) w = w.Substring(CornerHead.Length);
            foreach (var (needle, text) in s_Rules)
                if (w.IndexOf(needle, StringComparison.OrdinalIgnoreCase) >= 0) return Prefix + text;
            return corners ? Prefix + "the kerbs and markings leave no room for a box" : Fallback;
        }
    }
}
