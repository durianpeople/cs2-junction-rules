using System.Collections.Generic;
using Colossal;
using Colossal.IO.AssetDatabase;
using Game.Input;
using Game.Modding;
using Game.Settings;
using JunctionRules.Boxes;
using JunctionRules.Core;
using JunctionRules.Paint;
using JunctionRules.Systems;
using JunctionRules.Zipper;

namespace JunctionRules.Settings
{
    [FileLocation(nameof(JunctionRules))]
    [SettingsUIGroupOrder(kDrivingGroup, kBoxesGroup, kZipperGroup, kPaintGroup, kDebugGroup)]
    [SettingsUIShowGroupName(kDrivingGroup, kBoxesGroup, kZipperGroup, kPaintGroup, kDebugGroup)]
    [SettingsUIKeyboardAction(kToggleBoxToolAction, ActionType.Button, usages: new[] { "DefaultTool", "Editor", "Tool" })]
    [SettingsUIKeyboardAction(kToggleZipperToolAction, ActionType.Button, usages: new[] { "DefaultTool", "Editor", "Tool" })]
    public class JunctionRulesSettings : ModSetting
    {
        public const string kSection = "Main";
        public const string kDrivingGroup = "Driving";
        public const string kDebugGroup = "Debug";
        public const string kPaintGroup = "PaintTest";
        public const string kBoxesGroup = "YellowBoxes";
        public const string kToggleBoxToolAction = "ToggleYellowBoxTool";
        public const string kZipperGroup = "ZipperMerge";            // JR-T-067
        public const string kToggleZipperToolAction = "ToggleZipperTool";

        public JunctionRulesSettings(IMod mod) : base(mod)
        {
            SetDefaults();
        }

        /// <summary>
        /// Which car-driving system runs. Takes effect at the next simulation step (switchable in game, also while a
        /// city is running). Game's own (default) or the Junction Rules copy (blocked by the version gate if the game
        /// is not the version the copy was made from).
        /// </summary>
        [SettingsUISection(kSection, kDrivingGroup)]
        public CarDrivingMode CarDriving { get; set; }

        /// <summary>
        /// Stage 2: how a car judges the conflicts on its path through a junction. Stock (default): the game's own,
        /// conflict by conflict. Whole junction: wait just before the first path crossing (0.2.3: the only waiting
        /// spot, no mid-junction spots), one decision there for the whole path (stock judgement on each point, other cars
        /// projected to the car's own arrival time), plus a safety stop before the next uncrossed point if a missed car
        /// shows up and the car can still stop. Acts only while the copy drives; applies at the next simulation step.
        /// </summary>
        [SettingsUISection(kSection, kDrivingGroup)]
        public JunctionGapRule GapRule { get; set; }

        /// <summary>
        /// Stage 2, whole junction only: where a waiting car stands. Before the first crossing (default, owner ruling
        /// 14 Nov 2026) or at the stop line (the allowed variant).
        /// </summary>
        [SettingsUISection(kSection, kDrivingGroup)]
        public JunctionWaitingSpot WaitingSpot { get; set; }

        /// <summary>
        /// Stage 2, whole junction only (0.2.4, owner ruling 14 Nov 2026): between lanes with equal signs, a turn across
        /// the oncoming flow gives way to the oncoming straight (Core/TurnAcross.cs). Default on; next simulation step.
        /// </summary>
        [SettingsUISection(kSection, kDrivingGroup)]
        public bool TurnAcrossGivesWay { get; set; }

        /// <summary>
        /// 0.3.2 (JR-T-004, owner ask 15 Nov 2026): a car held by people on a crossing of its path (zebra, junction
        /// crosswalk, footway across a driveway) or by a cyclist riding the crossing stays stopped until they are clear:
        /// no creep through them after the game's 5 s timer, none through a person standing still (Core/CrossingPush.cs).
        /// Car against car stays stock. Default on; acts while the copy drives (with either gap rule); next simulation step.
        /// </summary>
        [SettingsUISection(kSection, kDrivingGroup)]
        public bool NoPushThroughPeople { get; set; }

        /// <summary>
        /// 0.3.6 (JR-T-008, second owner ruling 16 Nov 2026): master switch for the pass, default on. Off = exactly the
        /// game's behaviour (the people-pass system does nothing, its counter stays 0), for A/B tests.
        /// </summary>
        [SettingsUISection(kSection, kDrivingGroup)]
        public bool PeoplePassOn { get; set; }

        /// <summary>The wait slider is greyed out while the switch is off (SettingsUIDisableByCondition).</summary>
        public bool PeoplePassSliderDisabled() => !PeoplePassOn;

        /// <summary>The wait the pass uses now: 0 (off) when the switch is off, else the slider value (PeoplePass.Effective).</summary>
        public float PeoplePassEffectiveSeconds() => PeoplePass.Effective(PeoplePassOn, PeoplePassSeconds);

        /// <summary>
        /// 0.3.6 (JR-T-008, owner ask and ruling 16 Nov 2026): a person (or a cyclist) held at a crossing by a vehicle
        /// standing on it walks (rides) on through it after this many seconds of game time. Default 2 s; used only while PeoplePassOn;
        /// 0 also switches the pass off. Works with either Car driving mode
        /// (Systems/PeoplePassSystem.cs, Core/PeoplePass.cs); next simulation step.
        /// </summary>
        [SettingsUIDisableByCondition(typeof(JunctionRulesSettings), nameof(PeoplePassSliderDisabled))]
        [SettingsUISlider(min = PeoplePass.MinSeconds, max = PeoplePass.MaxSeconds, step = PeoplePass.StepSeconds, unit = "floatSingleFraction")]
        [SettingsUISection(kSection, kDrivingGroup)]
        public float PeoplePassSeconds { get; set; }

        /// <summary>
        /// 0.4.1 (JR-T-009, owner rule 16 Nov 2026): a car never stops on a zebra. It enters a zebra only when the zebra is
        /// clear of people, (Whole junction) every vehicle conflict point after it up to the next zebra or the end of the
        /// junction is clear, and there is room for the whole vehicle past it. Every zebra, also mid-block ones; with
        /// either gap rule (the stock rule gets the room check only). Default on; off = 0.4.0 behaviour
        /// (Core/ZebraSections.cs). Acts while the copy drives; next simulation step.
        /// </summary>
        [SettingsUISection(kSection, kDrivingGroup)]
        public bool ZebraNonBlocking { get; set; }

        /// <summary>The margin slider is greyed out while both rules that use it are off (0.4.2: shared with the yellow boxes).</summary>
        public bool ZebraMarginDisabled() => !ZebraNonBlocking && !BoxObey;

        /// <summary>
        /// 0.4.1: extra room (m) past a zebra on top of the car's whole length before it may enter (RoomScan; default 1 m,
        /// the game's own spacing per queued car).
        /// </summary>
        [SettingsUIDisableByCondition(typeof(JunctionRulesSettings), nameof(ZebraMarginDisabled))]
        [SettingsUISlider(min = RoomScan.MinMargin, max = RoomScan.MaxMargin, step = RoomScan.StepMargin, unit = "floatSingleFraction")]
        [SettingsUISection(kSection, kDrivingGroup)]
        public float ZebraRoomMargin { get; set; }

        /// <summary>
        /// JR-T-040 (1.6.0, A1); JR-T-045 (1.6.0-gap, rulings item 13): "Driver's sight distance": how far around its front tip a
        /// driver sees (m; Core SightView.Radius; default 200 since JR-T-088 step 5, was 100; a saved 100 becomes 200 once, MigrateSight), shared by the yellow box look-past and every give-way read of
        /// another vehicle. Always enabled (the property name is kept for saved settings). Next simulation step.
        /// </summary>
        [SettingsUISlider(min = LookTuning.SightMin, max = LookTuning.SightMax, step = LookTuning.SightStep, unit = "integer")]
        [SettingsUISection(kSection, kDrivingGroup)]
        public int BoxLookAheadMetres { get; set; }

        /// <summary>
        /// JR-T-040 (1.6.0, A3); JR-T-045: which vehicles block a driver's view (default large vehicles only), for the box
        /// look-past and every give-way read. JR-T-061s: by size tier (Core VehicleTier: Large only = tier 3, All = tiers 1-3). Always enabled (property name kept for saved settings). Next simulation step.
        /// </summary>
        [SettingsUISection(kSection, kDrivingGroup)]
        public BoxViewBlockers BoxViewBlockers { get; set; }

        /// <summary>
        /// JR-T-049 (owner ruling 23 Nov 2026): "Building shadow inset" (m, default 2, 0-5 step 0.5): every building footprint
        /// used for sight (box look-past and every give-way) is inset by this on every side (Core SightView.BuildingShadow);
        /// 0 = the full lot. Next simulation step.
        /// </summary>
        [SettingsUISlider(min = LookTuning.InsetMin, max = LookTuning.InsetMax, step = LookTuning.InsetStep, unit = "floatSingleFraction")]
        [SettingsUISection(kSection, kDrivingGroup)]
        public float BuildingShadowInset { get; set; }

        /// <summary>
        /// JR-T-040 (1.6.0, A4): how many seconds ahead a car projects the other cars when it judges a gap (the game's own 2 s
        /// look-ahead in the Whole junction projection, Core ArrivalProjection, and the reach of a vehicle an exit gives way
        /// to, Core ExitGiveWay). Default 2 s = 1.5.0. Next simulation step.
        /// </summary>
        [SettingsUISlider(min = LookTuning.LookAheadMin, max = LookTuning.LookAheadMax, step = LookTuning.LookAheadStep, unit = "floatSingleFraction")]
        [SettingsUISection(kSection, kDrivingGroup)]
        public float GiveWayLookAheadSeconds { get; set; }

        /// <summary>JR-T-040: the four look-ahead settings as the job's tuning int (Core LookTuning; defaults = 0).</summary>
        public int LookTuningValue() => LookTuning.Pack(BoxLookAheadMetres, GiveWayLookAheadSeconds, BoxViewBlockers == BoxViewBlockers.AllVehicles, BuildingShadowInset, BoxWalkingPaceKmh, RoundaboutEntryRule);

        /// <summary>
        /// 0.4.4 (JR-T-012, owner rule 16 Nov 2026): "Cars coming out of ANY building must give way, and when that building
        /// exit is a yellow box, must ALSO obey the yellow box rules." A vehicle leaving a building (drive, car park or
        /// depot gate) waits at the exit until the road lanes it crosses or merges into are clear (the Whole junction gap
        /// judgement, Core/ExitGiveWay.cs); at a boxed exit it also needs room past the band. On-duty emergency vehicles:
        /// stock. Default on; off = the 0.4.3 behaviour. Acts while the copy drives; next simulation step.
        /// </summary>
        [SettingsUISection(kSection, kDrivingGroup)]
        public bool ExitGiveWay { get; set; }

        /// <summary>
        /// 1.13.0 (JR-T-087, owner fix request 30 Nov 2026): a car entering a roundabout waits at its give-way spot until no
        /// ring car is approaching the merge (Whole junction gap judgement, in place of the game's ease-off) and the ring
        /// lane just past the merge has room for its whole length (Core/RoundaboutEntry.cs). Circulating cars are not held.
        /// Safety release after 60 s of waiting; on-duty emergency vehicles: stock. Default on; off = 1.12.1. Packed into
        /// the look tuning (bit 25); next simulation step.
        /// </summary>
        [SettingsUISection(kSection, kDrivingGroup)]
        public bool RoundaboutEntryRule { get; set; }

        // JR-T-014d (G11) BEGIN
        /// <summary>
        /// 0.4.8 (JR-T-014d, owner rule G11 17 Nov 2026): people crossing where there is no zebra (unmarked crossings) have
        /// no right of way. They wait at the kerb until approaching cars leave a safe gap (Systems/UnmarkedCrossingSystem.cs);
        /// cars do not hold for them, but never drive into a person already on the carriageway. Default on; off = 0.4.7.
        /// </summary>
        [SettingsUISection(kSection, kDrivingGroup)]
        public bool PeopleGiveWayUnmarked { get; set; }
        // JR-T-014d (G11) END

        // JR-T-047 (B2) BEGIN
        /// <summary>
        /// JR-T-047 (B2, owner 20/23 Nov 2026): people keep building accesses clear: they give way to a car about to use a
        /// drive, lot entrance or depot gate (also one standing at it for them, JR-T-052, 1.6.2; and keep out of the path the car will sweep, JR-T-053, 1.6.3, Core/AccessCorridor.cs), never stop on one (they wait before it until there is room past it), and a waiting
        /// queue never occupies one: waiters take the nearest free place to their stop outside it, on either side (fix 2,
        /// Systems/AccessClearSystem.cs, Core/AccessClear.cs). Default on from 1.6.0 (owner
        /// ruling 23 Nov 2026, JR-T-050; a new key, so saved settings without it load on); its counters run either way.
        /// </summary>
        [SettingsUISection(kSection, kDrivingGroup)]
        public bool PeopleKeepAccessesClear { get; set; }
        // JR-T-047 (B2) END

        /// <summary>Read-only: what runs now and the version gate result.</summary>
        [SettingsUISection(kSection, kDrivingGroup)]
        public string Status => StatusText();

        // ---- 0.4.0-probe (JR-T-007): yellow box selection tool; boxes saved in the city ----

        /// <summary>Keyboard shortcut that opens / closes the yellow box tool (rebindable; default Ctrl+Y).</summary>
        [SettingsUISection(kSection, kBoxesGroup)]
        [SettingsUIKeyboardBinding(BindingKeyboard.Y, kToggleBoxToolAction, ctrl: true)]
        public ProxyBinding ToggleBoxToolBinding { get; set; }

        /// <summary>Opens / closes the yellow box tool (same as the toolbar button and the shortcut).</summary>
        [SettingsUIButton]
        [SettingsUISection(kSection, kBoxesGroup)]
        public bool OpenBoxTool { set { BoxToolControl.Toggle(); } }

        private float m_YellowBoxMarkingMargin = MarkingMargin.Default;

        /// <summary>
        /// 0.4.2-probe: how far (m) every yellow box edge keeps clear of painted road markings (zebra stripes, stop /
        /// give-way lines), measured from the marking's painted edge. The paint list's "markingMargin" overrides it.
        /// </summary>
        [SettingsUISlider(min = MarkingMargin.Min, max = MarkingMargin.Max, step = MarkingMargin.Step, unit = "floatSingleFraction")]
        [SettingsUISection(kSection, kBoxesGroup)]
        public float YellowBoxMarkingMargin
        {
            get => m_YellowBoxMarkingMargin;
            set
            {
                m_YellowBoxMarkingMargin = value;
                // JR-T-007b-r F6: a paint-test.json markingMargin keeps overriding the slider (as in the paint).
                JunctionRules.Boxes.BoxStore.SetMarginSetting(value);
                PaintControl.ApplySettings();
            }
        }

        private float m_YellowBoxKerbClearance = KerbClearance.Default;

        /// <summary>
        /// 1.9.0 (JR-T-064, owner 28 Nov 2026): how far (m) every yellow box, border included, keeps clear of the kerb.
        /// Not in an older settings file: the field initializer (KerbClearance.Default) applies. JR-T-064f (review finding 4):
        /// the label shows two decimals (Game.UI.Unit.kFloatTwoFractions), so every 0.05 m step reads apart (0.45 vs 0.50).
        /// </summary>
        [SettingsUISlider(min = KerbClearance.Min, max = KerbClearance.Max, step = KerbClearance.Step, unit = "floatTwoFractions")]
        [SettingsUISection(kSection, kBoxesGroup)]
        public float YellowBoxKerbClearance
        {
            get => m_YellowBoxKerbClearance;
            set
            {
                m_YellowBoxKerbClearance = value;
                JunctionRules.Boxes.BoxStore.SetClearanceSetting(value);
                PaintControl.ApplySettings();
            }
        }

        private bool m_HideMarkingsUnderBoxes = false;

        /// <summary>
        /// 0.4.4 (JR-T-011 B, owner 16 Nov 2026): the road's own markings inside a painted yellow box (lane dashes, centre
        /// lines, arrows, painted speed numbers) are not drawn, so only the hatch shows. Render-side only, never saved
        /// (Paint/MarkingHider.cs). JR-T-013e (G2): default OFF until the owner's live gates K1 (save with it on, load without
        /// the mod: markings intact) and K2 (add / remove a box, toggle: markings go / come back at once) pass; off = the 0.4.3
        /// look (markings show through the box).
        /// </summary>
        [SettingsUISection(kSection, kBoxesGroup)]
        public bool HideMarkingsUnderBoxes
        {
            get => m_HideMarkingsUnderBoxes;
            set { m_HideMarkingsUnderBoxes = value; PaintControl.ApplySettings(); }
        }

        /// <summary>
        /// 0.4.2 (JR-T-010, owner rule 16 Nov 2026, UK yellow box): a car does not enter a box the owner placed (junction or
        /// entrance) unless there is room for its whole length past it; default on; off = 0.4.1 driving (Core/BoxDriving.cs).
        /// Acts while the copy drives; next simulation step.
        /// </summary>
        [SettingsUISection(kSection, kBoxesGroup)]
        public bool BoxObey { get; set; }

        /// <summary>The box sub-settings are greyed out while the box rule is off. (1.5.0, JR-T-038: the UK right-turn setting
        /// "turning across oncoming traffic may wait in the box" is retired; past the line every car drives as at any junction.)</summary>
        public bool BoxSubSettingsDisabled() => !BoxObey;

        /// <summary>
        /// JR-T-022 (owner 19 Nov 2026): a car about to enter a box judges the whole stretch ahead (every vehicle before, in
        /// and past the box, their speeds, the room beyond them), not only the car right in front: when the vehicles past the
        /// box are clearly moving away, each is expected to keep going and to stop only behind a queue or vehicle it can see
        /// standing (or at a red light), and that leaves the room, it does not pause at the line (Core RoomScan.LookPast; 1.2.0).
        /// JR-T-055 (1.6.5): each seen vehicle counts at its predicted stop point (standing, braking, or carrying on; Core StopPoint). JR-T-056 (1.6.6): at or below the walking pace it stands; braking is read over two updates. JR-T-024: with it, people walking across a box's exit zebra let the car in to wait just
        /// before the zebra when the road past has room free now; someone standing there on its way holds it at the line (Core
        /// ExitZebraWait; JR-T-024b: cyclists are not people, as in the game's own check). Default on; off = 1.0.1 driving. Greyed out while the box rule is off.
        /// </summary>
        [SettingsUIDisableByCondition(typeof(JunctionRulesSettings), nameof(BoxSubSettingsDisabled))]
        [SettingsUISection(kSection, kBoxesGroup)]
        public bool BoxLookPast { get; set; }

        /// <summary>JR-T-040: the look-past's own settings are greyed out while the box rule or the look-past is off.</summary>
        public bool LookPastSubSettingsDisabled() => !BoxObey || !BoxLookPast;

        // JR-T-055 (1.6.5, owner ruling 25 Nov 2026): the A2 slider "Clearly moving speed at a box" (BoxMovingSpeedKmh) is gone:
        // a seen vehicle counts at its predicted stop point (Core StopPoint). A value saved by 1.6.0-1.6.4 is a key with no
        // property now: the game's settings loader skips it (as the 1.5.0 turner setting).

        /// <summary>
        /// JR-T-056 (1.6.6, owner ruling 25 Nov 2026): "Walking pace" (km/h, default 5, 0-15 step 1; 0 = off = 1.6.5): a seen
        /// vehicle this slow or slower counts as standing where it is, braking or not (Core StopPoint.Stands, RoomScan.WalkingPace).
        /// A NEW key (not the retired A2 BoxMovingSpeedKmh, so an old saved 18 never comes back as this value); settings saved
        /// before 1.6.6 have no such key and load the default from SetDefaults (the constructor runs it before the load).
        /// Next simulation step.
        /// </summary>
        [SettingsUIDisableByCondition(typeof(JunctionRulesSettings), nameof(LookPastSubSettingsDisabled))]
        [SettingsUISlider(min = StopPoint.WalkingPaceKmhMin, max = StopPoint.WalkingPaceKmhMax, step = StopPoint.WalkingPaceKmhStep, unit = "integer")]
        [SettingsUISection(kSection, kBoxesGroup)]
        public int BoxWalkingPaceKmh { get; set; }

        /// <summary>
        /// 0.4.7 (JR-T-013d, gap G6, owner rule 17 Nov 2026): no car parks inside a yellow box, whether or not the road has
        /// kerbside parking there. Every parking slot whose space overlaps a box (junction or exit box) is blocked the way
        /// the game blocks slots at driveways (Parking/BoxParkingSystem.cs); cars already parked there leave normally.
        /// Runtime only: nothing extra is saved with the city. Default on; off = 0.4.6 (cars may park in boxes).
        /// </summary>
        [SettingsUISection(kSection, kBoxesGroup)]
        public bool NoParkingInBoxes { get; set; }

        // ---- 1.10.0 (JR-T-067): zipper merge (the Zipper Merge mod as a Junction Rules module) ----

        /// <summary>
        /// Master switch of the zipper merge. Default off (a new key: saved settings without it load off). On: at every
        /// zipper connection placed with the zipper tool, the cars of the source lanes merge in order of their distance to the
        /// merge point and are eased to the minimum gap behind the car in front (1.10.1). Acts only while the Junction Rules copy drives.
        /// </summary>
        [SettingsUISection(kSection, kZipperGroup)]
        public bool ZipperOn { get; set; }

        /// <summary>JR-T-069 (1.11.0): draw the stock curved merge arrows on the merging lanes of every active zipper (render only, nothing saved). Default on.</summary>
        [SettingsUISection(kSection, kZipperGroup)]
        public bool ZipperShowMergeArrows { get; set; } = true;

        /// <summary>JR-T-080 (1.11.4): hide the stock dashed lane line between the merging lanes inside a zipper merge (render only, nothing saved). Default on.</summary>
        [SettingsUISection(kSection, kZipperGroup)]
        public bool ZipperHideMergeLine { get; set; } = true;

        private float m_ZipperPlanFromMetres = ZipperLimits.PlanFromDefault;
        private float m_ZipperMinGapMetres = ZipperLimits.MinGapDefault;
        private float m_ZipperEasingRate = ZipperLimits.EasingRateDefault;
        private float m_ZipperTurnTimeoutSeconds = ZipperLimits.TimeoutDefault;

        /// <summary>
        /// Hidden since 1.12.0 (JR-T-084, owner 29 Nov): the former global "Plan the zip from" (m, default 120, 50-250).
        /// The look-up distance is set per zipper in the zipper tool (Ctrl+M) and saved on its links. This stored value is
        /// kept, without UI, only as (a) the look-up distance of zipper links saved before 1.12.0 (they have none of their
        /// own) and (b) the look-up distance a newly drawn zipper starts with. Not reset in SetDefaults: "Reset" in the
        /// options must not change how old zippers behave.
        /// </summary>
        [SettingsUIHidden]
        public float ZipperPlanFromMetres
        {
            get => m_ZipperPlanFromMetres;
            set => m_ZipperPlanFromMetres = ZipperLimits.PlanFrom(value);
        }

        /// <summary>JR-T-073 addendum C (1.11.1): the gap a merging car is eased to behind the car in front of it in merge
        /// order (other lane) is the game's own following distance behind that car (Zipper/Core/ZipStock.cs: grows with
        /// speed, about 1 m at standstill). Default on; off = the fixed "Minimum gap" below. Settings saved before 1.11.1 get
        /// it on (<see cref="MigrateZipper"/>, schema 2).</summary>
        [SettingsUISection(kSection, kZipperGroup)]
        public bool ZipperUseGameGap { get; set; } = true;

        /// <summary>The "Minimum gap" slider is greyed out while "Use the game's following distance" is on.</summary>
        public bool ZipperMinGapDisabled() => ZipperUseGameGap;

        /// <summary>1.10.1 (JR-T-068): bumper-to-bumper gap (m) a merging car is eased to behind the car in front of it in
        /// merge order (default 5, 0.5-15; floor 0.5 m since JR-T-073). Replaces 1.10.0's "Gap between merging cars" (s), dropped by
        /// <see cref="MigrateZipper"/>. Used only while <see cref="ZipperUseGameGap"/> is off (JR-T-073 addendum C).</summary>
        [SettingsUIDisableByCondition(typeof(JunctionRulesSettings), nameof(ZipperMinGapDisabled))]
        [SettingsUISlider(min = ZipperLimits.MinGapMin, max = ZipperLimits.MinGapMax, step = ZipperLimits.MinGapStep, unit = "floatSingleFraction")]
        [SettingsUISection(kSection, kZipperGroup)]
        public float ZipperMinGapMetres
        {
            get => m_ZipperMinGapMetres;
            set => m_ZipperMinGapMetres = ZipperLimits.MinGap(value);
        }

        /// <summary>1.10.1 (JR-T-068): largest planned slow-down (m/s²) while a merging car is eased to its gap. 1.11.4
        /// (JR-T-077d, owner N1): "Strongest braking for merging", the ceiling of the necessary-speed planner (default 2.5,
        /// 1-3); the key stays ZipperEasingRate (schema 3 migrates an old default 1.2).</summary>
        [SettingsUISlider(min = ZipperLimits.EasingRateMin, max = ZipperLimits.EasingRateMax, step = ZipperLimits.EasingRateStep, unit = "floatSingleFraction")]
        [SettingsUISection(kSection, kZipperGroup)]
        public float ZipperEasingRate
        {
            get => m_ZipperEasingRate;
            set => m_ZipperEasingRate = ZipperLimits.EasingRate(value);
        }

        /// <summary>Seconds a lane keeps the turn while its car does not come (default 8, 2-30).</summary>
        [SettingsUISlider(min = ZipperLimits.TimeoutMin, max = ZipperLimits.TimeoutMax, step = ZipperLimits.TimeoutStep, unit = "integer")]
        [SettingsUISection(kSection, kZipperGroup)]
        public float ZipperTurnTimeoutSeconds
        {
            get => m_ZipperTurnTimeoutSeconds;
            set => m_ZipperTurnTimeoutSeconds = ZipperLimits.Timeout(value);
        }

        /// <summary>Writes the zipper's turn changes to the mod log (throttled). Default off.</summary>
        [SettingsUISection(kSection, kZipperGroup)]
        public bool ZipperLogTurns { get; set; }

        /// <summary>Read-only: what the zipper does now.</summary>
        [SettingsUISection(kSection, kZipperGroup)]
        public string ZipperStatus => ZipperToolControl.Status();

        /// <summary>Keyboard shortcut that opens / closes the zipper tool (rebindable; default Ctrl+M).</summary>
        [SettingsUISection(kSection, kZipperGroup)]
        [SettingsUIKeyboardBinding(BindingKeyboard.M, kToggleZipperToolAction, ctrl: true)]
        public ProxyBinding ToggleZipperToolBinding { get; set; }

        /// <summary>Opens / closes the zipper tool (same as the toolbar button and the shortcut).</summary>
        [SettingsUIButton]
        [SettingsUISection(kSection, kZipperGroup)]
        public bool OpenZipperTool { set { ZipperToolControl.Toggle(); } }

        // ---- stage 3 probe (0.3.0-probe): yellow box paint test, draw-only, default off; 1.0.0: developer options ----

        private bool m_YellowBoxPaintTest;
        private BoxPaintMode m_PaintMode;
        private BoxPaintLayers m_PaintLayers = PaintSettingsMigration.Default;

        /// <summary>
        /// Stage 3 probe: paints UK yellow boxes on the junctions listed in ModsData/JunctionRules/paint-test.json with
        /// the game's surface shader. Draw-only (nothing saved, no entity touched, no driving change). Default off; off =
        /// the paint system does not run at all.
        /// </summary>
        [SettingsUIDeveloper] // 1.0.0: developer option, shown only with the -developerMode launch option
        [SettingsUISection(kSection, kPaintGroup)]
        public bool YellowBoxPaintTest
        {
            get => m_YellowBoxPaintTest;
            set { m_YellowBoxPaintTest = value; PaintControl.ApplySettings(); }
        }

        /// <summary>What the paint test draws: hatch (border + diagonals), plain fill, or outline only.</summary>
        [SettingsUIDeveloper] // 1.0.0: developer option, shown only with the -developerMode launch option
        [SettingsUISection(kSection, kPaintGroup)]
        public BoxPaintMode PaintMode
        {
            get => m_PaintMode;
            set { m_PaintMode = value; PaintControl.ApplySettings(); }
        }

        /// <summary>Decal layers the paint goes onto: Roads (2, default) or Roads + Other (34), or 39 like G87 (debug).</summary>
        [SettingsUIDeveloper] // 1.0.0: developer option, shown only with the -developerMode launch option
        [SettingsUISection(kSection, kPaintGroup)]
        public BoxPaintLayers PaintLayers
        {
            get => m_PaintLayers;
            set { m_PaintLayers = value; PaintControl.ApplySettings(); }
        }

        /// <summary>
        /// Hidden: settings schema version (0.3.5, PaintSettingsMigration). 0 = saved by 0.3.4-probe or older; the load
        /// in Mod.OnLoad migrates once (a saved Roads + Other from probe step S6 goes back to Roads) and writes 1.
        /// Deliberately NOT reset in SetDefaults: after "Reset to defaults" a later Roads + Other choice must survive the
        /// next load (a reset version would migrate it back to Roads).
        /// </summary>
        [SettingsUIHidden]
        public int PaintSettingsVersion { get; set; }

        /// <summary>
        /// Hidden: diagnostics schema (Core/DiagnosticsMigration). 0.4.8-0.4.12-probe wrote 1 after switching "Log navigation
        /// timing" and "Exit trace (log)" on once for the probe's evidence. 1.0.0 (first public release) never switches them
        /// on: a fresh install keeps them off, and a probe's saved 1 switches both off once (they are developer options now).
        /// Not reset in SetDefaults.
        /// </summary>
        [SettingsUIHidden]
        public int DiagnosticsVersion { get; set; }

        public const int DiagnosticsCurrent = DiagnosticsMigration.Current;

        /// <summary>1.0.0: the one-time diagnostics migration (Mod.OnLoad, after MigrateAfterLoad); returns a log line or null.</summary>
        public string MigrateDiagnostics()
        {
            bool timing = DebugTiming, trace = ExitTrace;
            if (!DiagnosticsMigration.Migrate(DiagnosticsVersion, ref timing, ref trace, out bool changed)) return null;
            int from = DiagnosticsVersion;
            DebugTiming = timing;
            ExitTrace = trace;
            DiagnosticsVersion = DiagnosticsCurrent;
            ApplyAndSave();
            return changed
                ? $"settings: diagnostics schema {from} -> {DiagnosticsCurrent}: the probe's timing log and exit trace switched off (developer options; -developerMode shows them)"
                : $"settings: diagnostics schema {from} -> {DiagnosticsCurrent}: timing log {(timing ? "on" : "off")}, exit trace {(trace ? "on" : "off")} kept";
        }

        /// <summary>Re-reads the test list file and rebuilds every box.</summary>
        [SettingsUIButton]
        [SettingsUIDeveloper] // 1.0.0: developer option, shown only with the -developerMode launch option
        [SettingsUISection(kSection, kPaintGroup)]
        public bool PaintRefresh { set { PaintControl.Refresh(); } }

        /// <summary>Adds the junction node at the camera centre to the test list file (read-only pick; writes only the list file).</summary>
        [SettingsUIButton]
        [SettingsUIDeveloper] // 1.0.0: developer option, shown only with the -developerMode launch option
        [SettingsUISection(kSection, kPaintGroup)]
        public bool PaintAddCameraJunction { set { PaintControl.AddCameraJunction(); } }

        /// <summary>Writes the paint cost line to the log now.</summary>
        [SettingsUIButton]
        [SettingsUIDeveloper] // 1.0.0: developer option, shown only with the -developerMode launch option
        [SettingsUISection(kSection, kPaintGroup)]
        public bool PaintLogCost { set { PaintControl.LogCost(); } }

        /// <summary>Read-only: what the paint test does now.</summary>
        [SettingsUIDeveloper] // 1.0.0: developer option, shown only with the -developerMode launch option
        [SettingsUISection(kSection, kPaintGroup)]
        public string PaintStatus => PaintControl.Status();

        /// <summary>Logs per-window timing of the active navigation job (game's or copy's). Off: no cost.</summary>
        [SettingsUIDeveloper] // 1.0.0: developer option, shown only with the -developerMode launch option
        [SettingsUISection(kSection, kDebugGroup)]
        public bool DebugTiming { get; set; }

        /// <summary>
        /// 0.4.7 (JR-T-013a, G1): one log line per vehicle leaving a building or a parking space (its first wait at the
        /// exit, its hand-over to the road lane): vehicle, building, path, decision, boxed. At most Core
        /// ExitTrace.MaxLinesPerSecond lines a second. Needs "Vehicles leaving buildings give way". Default off.
        /// </summary>
        [SettingsUIDeveloper] // 1.0.0: developer option, shown only with the -developerMode launch option
        [SettingsUISection(kSection, kDebugGroup)]
        public bool ExitTrace { get; set; }

        /// <summary>
        /// Probe aid: let the copy run when the game version matches but the vanilla code hash does not (only a
        /// hashing difference between runtimes can cause that on an unchanged game). Never skips the version check.
        /// Read at game start (restart the game after changing it).
        /// </summary>
        [SettingsUIDeveloper] // 1.0.0: developer option, shown only with the -developerMode launch option
        [SettingsUISection(kSection, kDebugGroup)]
        public bool SkipCodeHashCheck { get; set; }

        /// <summary>
        /// JR-T-013b (G4): starts the watch-one-junction log at the junction the camera looks at (any junction, boxed or
        /// not). Default off: nothing is watched until this is pressed; not saved (a load clears it).
        /// </summary>
        [SettingsUIButton]
        [SettingsUIDeveloper] // 1.0.0: developer option, shown only with the -developerMode launch option
        [SettingsUISection(kSection, kDebugGroup)]
        public bool WatchCameraJunction { set { WatchHandoff.PickRequested = true; } }

        /// <summary>JR-T-013b (G4): stops the watch-one-junction log.</summary>
        [SettingsUIButton]
        [SettingsUIDeveloper] // 1.0.0: developer option, shown only with the -developerMode launch option
        [SettingsUISection(kSection, kDebugGroup)]
        public bool WatchStop { set { WatchHandoff.StopRequested = true; } }

        public override void SetDefaults()
        {
            CarDriving = CarDrivingMode.GameOwn;
            GapRule = JunctionGapRule.Stock;
            WaitingSpot = JunctionWaitingSpot.BeforeFirstCrossing;
            TurnAcrossGivesWay = true;
            NoPushThroughPeople = true;
            PeoplePassOn = true;
            PeoplePassSeconds = PeoplePass.DefaultSeconds;
            YellowBoxMarkingMargin = MarkingMargin.Default;
            YellowBoxKerbClearance = KerbClearance.Default;
            ZebraNonBlocking = true;
            ZebraRoomMargin = RoomScan.DefaultMargin;
            ExitGiveWay = true;
            RoundaboutEntryRule = true;   // JR-T-087
            PeopleGiveWayUnmarked = true; // JR-T-014d (G11)
            PeopleKeepAccessesClear = AccessClear.DefaultOn; // JR-T-047 (B2)
            BoxObey = true;
            HideMarkingsUnderBoxes = false;
            BoxLookPast = true;   // JR-T-022
            BoxLookAheadMetres = (int)RoomScan.LookPastSightMetres;   // JR-T-040 (A1)
            BoxViewBlockers = BoxViewBlockers.LargeVehicles;          // JR-T-040 (A3)
            BoxWalkingPaceKmh = StopPoint.DefaultWalkingPaceKmh;      // JR-T-056 (5 km/h)
            BuildingShadowInset = LookTuning.DefaultInset;            // JR-T-049
            GiveWayLookAheadSeconds = ArrivalProjection.StockLookAhead;   // JR-T-040 (A4)
            YellowBoxPaintTest = false;
            PaintMode = BoxPaintMode.Hatch;
            PaintLayers = PaintSettingsMigration.Default;
            NoParkingInBoxes = true;
            ZipperOn = false;                                             // JR-T-067: off by default
            ZipperShowMergeArrows = true;                                 // JR-T-069: arrows on by default
            ZipperHideMergeLine = true;                                   // JR-T-080: no lane line in the taper by default
            // ZipperPlanFromMetres: hidden since 1.12.0 (JR-T-084), deliberately not reset (old zippers keep their value)
            ZipperUseGameGap = true;                                      // JR-T-073 C: the game's following distance
            ZipperMinGapMetres = ZipperLimits.MinGapDefault;
            ZipperEasingRate = ZipperLimits.EasingRateDefault;
            ZipperTurnTimeoutSeconds = ZipperLimits.TimeoutDefault;
            ZipperLogTurns = false;
            DebugTiming = false;   // 1.0.0: developer option, off for players
            ExitTrace = false;     // 1.0.0: developer option, off for players
            SkipCodeHashCheck = false;
        }

        /// <summary>
        /// One-time migration after loading the saved settings (0.3.5): a "paint onto" of Roads + Other saved by the
        /// 0.3.0-0.3.4 probe step goes back to the Roads default; any other value is kept. Returns a log line, or null
        /// when nothing was due. 1.10.0 (JR-T-067): the zipper keys were new and load at the defaults (zipper off); nothing
        /// is read from the Zipper Merge mod's own settings. 1.10.1 (JR-T-068): the zipper schema has its own migration,
        /// <see cref="MigrateZipper"/>.
        /// </summary>
        public string MigrateAfterLoad()
        {
            if (PaintSettingsVersion >= PaintSettingsMigration.Current) return null;
            BoxPaintLayers before = PaintLayers;
            BoxPaintLayers after = PaintSettingsMigration.Migrate(PaintSettingsVersion, before, out bool changed);
            if (changed) PaintLayers = after;
            int from = PaintSettingsVersion;
            PaintSettingsVersion = PaintSettingsMigration.Current;
            ApplyAndSave();
            return changed
                ? $"settings migrated (schema {from} -> {PaintSettingsMigration.Current}): yellow box paint onto {before} -> {after} (the new default; {before} stays selectable)"
                : $"settings schema {from} -> {PaintSettingsMigration.Current}: yellow box paint onto {before} kept";
        }

        /// <summary>
        /// Hidden: zipper settings schema (Core/ZipperSettingsMigration, 1.10.1 JR-T-068). Deliberately NOT reset in
        /// SetDefaults (like the other schema versions).
        /// </summary>
        [SettingsUIHidden]
        public int ZipperSettingsVersion { get; set; }

        /// <summary>
        /// Hidden developer switch (JR-T-083): the zipper planner's live trace file (empty = off, the default). Edit
        /// "ZipperTraceFile" in JunctionRules.coc with the game closed; the environment variable JR_ZIP_TRACE wins
        /// (Zipper/ZipperTrace.cs). Not reset in SetDefaults, so "Reset" in the options does not clear a trace setup.
        /// </summary>
        [SettingsUIHidden]
        public string ZipperTraceFile { get; set; }

        /// <summary>
        /// 1.10.1 (JR-T-068): one-time zipper settings migration after loading. 1.10.0's "Gap between merging cars"
        /// (ZipperSettingsMigration.RemovedKeys) is no longer a setting, so the load ignores its saved value; this saves
        /// once so the settings file is rewritten without it. "Minimum gap" and "Easing rate" keep their defaults when
        /// the file has none. 1.11.1 (JR-T-073 addendum C, schema 2): "Use the game's following distance" is set on.
        /// 1.11.4 (JR-T-077d, schema 3): a saved old default "Easing rate" 1.2 becomes the new "Strongest braking for
        /// merging" default 2.5.
        /// Returns a log line, or null when nothing was due.
        /// </summary>
        public string MigrateZipper()
        {
            if (!ZipperSettingsMigration.Due(ZipperSettingsVersion)) return null;
            int from = ZipperSettingsVersion;
            ZipperUseGameGap = ZipperSettingsMigration.UseGameGap(from, ZipperUseGameGap);   // JR-T-073 C: on for older saves
            float ceilingBefore = ZipperEasingRate;
            ZipperEasingRate = ZipperSettingsMigration.BrakingCeiling(from, ceilingBefore, ZipperLimits.EasingRateOldDefault, ZipperLimits.EasingRateDefault);   // JR-T-077d: old default 1.2 -> 2.5
            ZipperSettingsVersion = ZipperSettingsMigration.Current;
            ApplyAndSave();
            return $"settings: zipper schema {from} -> {ZipperSettingsMigration.Current}: dropped {string.Join(", ", ZipperSettingsMigration.RemovedKeys)} (1.10.0 time gap); game following distance {(ZipperUseGameGap ? "on" : "off")}; minimum gap {ZipperMinGapMetres.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture)} m, strongest braking for merging {ceilingBefore.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture)} -> {ZipperEasingRate.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture)} m/s2";
        }

        /// <summary>
        /// Hidden: driver's sight schema (Core/SightSettingsMigration, JR-T-088 step 5). Not reset in SetDefaults (like
        /// the other schema versions), so a 100 chosen after the migration survives later loads.
        /// </summary>
        [SettingsUIHidden]
        public int SightSettingsVersion { get; set; }

        /// <summary>
        /// JR-T-088 step 5 (owner ruling 1, 1 Dec 2026): one-time migration after loading: a saved "Driver's sight
        /// distance" of exactly 100 m (the old default) becomes the new default 200 m; any other value is kept.
        /// Returns a log line, or null when nothing was due.
        /// </summary>
        public string MigrateSight()
        {
            if (!SightSettingsMigration.Due(SightSettingsVersion)) return null;
            int from = SightSettingsVersion;
            int before = BoxLookAheadMetres;
            BoxLookAheadMetres = SightSettingsMigration.SightMetres(from, before);
            SightSettingsVersion = SightSettingsMigration.Current;
            ApplyAndSave();
            return before != BoxLookAheadMetres
                ? $"settings: sight schema {from} -> {SightSettingsMigration.Current}: driver's sight distance {before} m -> {BoxLookAheadMetres} m (the new default; {before} m stays selectable)"
                : $"settings: sight schema {from} -> {SightSettingsMigration.Current}: driver's sight distance {before} m kept";
        }

        public static string StatusText()
        {
            return CopyAcquisition.StatusText(CarDrivingSwitchSystem.Running, Mod.Gate, Mod.CopyRegistered, CarDrivingSwitchSystem.CopyState);
        }
    }

    public class LocaleEN : IDictionarySource
    {
        private readonly JunctionRulesSettings m_Setting;

        public LocaleEN(JunctionRulesSettings setting) { m_Setting = setting; }

        public IEnumerable<KeyValuePair<string, string>> ReadEntries(IList<IDictionaryEntryError> errors, Dictionary<string, int> indexCounts)
        {
            return new Dictionary<string, string>
            {
                { m_Setting.GetSettingsLocaleID(), "Junction Rules" },
                { m_Setting.GetOptionTabLocaleID(JunctionRulesSettings.kSection), "Main" },
                { m_Setting.GetOptionGroupLocaleID(JunctionRulesSettings.kDrivingGroup), "Car driving" },
                { m_Setting.GetOptionGroupLocaleID(JunctionRulesSettings.kDebugGroup), "Debug" },

                { m_Setting.GetOptionLabelLocaleID(nameof(JunctionRulesSettings.CarDriving)), "Car driving" },
                { m_Setting.GetOptionDescLocaleID(nameof(JunctionRulesSettings.CarDriving)),
                    "Which car-driving system runs. Game's own (default): the game's own car driving; the driving rules below do nothing. Junction Rules: the game's car driving with Junction Rules' changes (a Burst-compiled copy that runs in the same place in the simulation); switch to it to use the driving rules below and the yellow box rules. Changes take effect at the next simulation step, also while a city is running. Junction Rules only runs on the game version it was made for; otherwise the game's own keeps running and Status says why." },
                { m_Setting.GetEnumValueLocaleID(CarDrivingMode.GameOwn), "Game's own" },
                { m_Setting.GetEnumValueLocaleID(CarDrivingMode.JunctionRulesCopy), "Junction Rules" },

                { m_Setting.GetOptionLabelLocaleID(nameof(JunctionRulesSettings.GapRule)), "Junction gap rule" },
                { m_Setting.GetOptionDescLocaleID(nameof(JunctionRulesSettings.GapRule)),
                    "How cars judge the conflicts on their path through a junction. Stock (default): the game's own, conflict by conflict. Whole junction: a car that has to wait stops just before the first point where its path crosses another lane's path (at the stop line if that is at the junction edge; STOP signs still stop at the line first), then goes only when the game's own judgement finds every conflict on its whole path clear, with the other cars projected to the time this car needs to reach each conflict (cars on the approach lanes count too). There is no waiting spot inside the junction, also not on a central reservation. While crossing it keeps checking the conflicts it has not reached yet in the same way: if one is no longer clear and it can still stop with normal braking, it stops just before it (safety stop) and waits until the rest is clear; otherwise it brakes only to avoid hitting anything. Acts only while Car driving is Junction Rules. Changes take effect at the next simulation step." },
                { m_Setting.GetEnumValueLocaleID(JunctionGapRule.Stock), "Stock (conflict by conflict)" },
                { m_Setting.GetEnumValueLocaleID(JunctionGapRule.WholeJunction), "Whole junction" },

                { m_Setting.GetOptionLabelLocaleID(nameof(JunctionRulesSettings.WaitingSpot)), "Whole junction: waiting spot" },
                { m_Setting.GetOptionDescLocaleID(nameof(JunctionRulesSettings.WaitingSpot)),
                    "Only with the Whole junction rule. Before the first crossing (default): a car that has to wait moves into the junction up to the point just before its path first crosses another lane's path (for example a turner across oncoming traffic on a green waits before the first oncoming lane). At the stop line: every car waits at the line instead. Changes take effect at the next simulation step." },
                { m_Setting.GetEnumValueLocaleID(JunctionWaitingSpot.BeforeFirstCrossing), "Before the first crossing" },
                { m_Setting.GetEnumValueLocaleID(JunctionWaitingSpot.StopLine), "At the stop line" },

                { m_Setting.GetOptionLabelLocaleID(nameof(JunctionRulesSettings.TurnAcrossGivesWay)), "Whole junction: turning across oncoming traffic gives way" },
                { m_Setting.GetOptionDescLocaleID(nameof(JunctionRulesSettings.TurnAcrossGivesWay)),
                    "Only with the Whole junction rule. On (default): where neither direction has a sign or signal priority over the other, a car turning across the oncoming traffic (right turns where cars drive on the left, left turns where they drive on the right) gives way to the oncoming cars going straight on, and an oncoming car going straight on does not wait just because the turner has reserved its way through; it still brakes for a turner that is physically in its path. Off: the game's own priority. Changes take effect at the next simulation step." },

                { m_Setting.GetOptionLabelLocaleID(nameof(JunctionRulesSettings.NoPushThroughPeople)), "Cars never push through people on crossings" },
                { m_Setting.GetOptionDescLocaleID(nameof(JunctionRulesSettings.NoPushThroughPeople)),
                    "On (default): a car waiting for people on a crossing of its path (a zebra or a crossing at a junction), or for a cyclist riding across it, keeps waiting until they are clear, however long that takes. At a building access the pavement is not a crossing: the car stops this way only for a person actually in its way there, and a person standing beside its way does not hold it. Off: the game's own behaviour, where after about 5 seconds the car creeps on at walking pace through the people (and creeps at once past a person standing still). Cars waiting for other cars are not changed. Works with either junction gap rule, only while Car driving is Junction Rules. Changes take effect at the next simulation step." },

                { m_Setting.GetOptionLabelLocaleID(nameof(JunctionRulesSettings.PeoplePassOn)), "People pass a car that blocks them" },
                { m_Setting.GetOptionDescLocaleID(nameof(JunctionRulesSettings.PeoplePassOn)),
                    "On (default): a person or cyclist held on a crossing by a vehicle standing across it goes on through the vehicle after the wait set below. Off: exactly the game's behaviour (they wait as long as the vehicle stands), for comparison. Works with either Car driving setting. Changes take effect at the next simulation step." },
                { m_Setting.GetOptionLabelLocaleID(nameof(JunctionRulesSettings.PeoplePassSeconds)), "People pass a car that blocks a crossing after (s)" },
                { m_Setting.GetOptionDescLocaleID(nameof(JunctionRulesSettings.PeoplePassSeconds)),
                    "A person walking a crossing (a zebra or a crossing at a junction) or the pavement across a building access who is held by a car or other vehicle standing on it walks on through the vehicle after this many seconds; a cyclist riding the crossing likewise rides on through it at walking pace. Default 2 seconds. Used only while People pass a car that blocks them is on; 0 also switches the pass off. Cars still never push through people (setting above). Works with either Car driving setting. Changes take effect at the next simulation step." },

                { m_Setting.GetOptionLabelLocaleID(nameof(JunctionRulesSettings.ZebraNonBlocking)), "Cars never stop on a zebra" },
                { m_Setting.GetOptionDescLocaleID(nameof(JunctionRulesSettings.ZebraNonBlocking)),
                    "On (default): a car drives onto a zebra only when it can also leave it. The zebra must be clear of people, there must be room for the whole vehicle (trailers included) past it in the queue ahead, and with the Whole junction rule every crossing point with other lanes after the zebra up to the next zebra (or the end of the junction) must be clear too; it waits before the zebra until then. Where the whole vehicle cannot wait between two zebras (or between a zebra and the crossing points before it), it decides at the earlier waiting spot and never waits with its tail on a zebra. When people walking across the later zebra are then the only reason to wait, it drives up and waits right before that zebra (its rear may still stand over a lane it has already crossed), unless there is no room past the zebra, traffic could reach it while it waits there, or the junction is a yellow box; someone standing still on that zebra counts as no room (as at a yellow box), so the car waits at the earlier spot (Whole junction rule only; with the Stock rule it waits at the earlier spot). Applies to every zebra, also mid-block ones, with either junction gap rule (the Stock rule gets the room check only). At a zebra with a pedestrian light that is red or ending for the people, a car may stand on the zebra while it gives way (e.g. turning across oncoming traffic), but it still does not drive onto it while there is no room past it. Off: as in the game. Only while Car driving is Junction Rules. Changes take effect at the next simulation step." },
                { m_Setting.GetOptionLabelLocaleID(nameof(JunctionRulesSettings.ZebraRoomMargin)), "Room margin past a zebra or yellow box (m)" },
                { m_Setting.GetOptionDescLocaleID(nameof(JunctionRulesSettings.ZebraRoomMargin)),
                    "Extra space, on top of the vehicle's own length, that must be free past a zebra (setting Cars never stop on a zebra) or past a yellow box (setting Cars obey yellow boxes) before a car drives onto it. A moving queue counts the distance the car ahead needs to stop (the game's own measure), so a queue that keeps moving lets cars in. Default 1 m. Larger: fewer tails left on a zebra, more waiting. Changes take effect at the next simulation step." },
                { m_Setting.GetOptionLabelLocaleID(nameof(JunctionRulesSettings.GiveWayLookAheadSeconds)), "Give-way look-ahead time (s)" },
                { m_Setting.GetOptionDescLocaleID(nameof(JunctionRulesSettings.GiveWayLookAheadSeconds)), "How many seconds ahead a car pictures where the other cars will be when it judges a gap: with the Whole junction gap rule (on top of the time it needs to get there) and when a vehicle leaves a building and gives way to traffic on the road. Default 2 s, the game's own look-ahead. Longer: cars wait for bigger gaps (safer, slower); shorter: they take smaller gaps; 0 s: only where the other cars are now and the time to get there. A driver only reads the cars it can see (Driver's sight distance), so the look-ahead reaches no further than that distance: a car beyond it is not waited for however far ahead it is pictured. Changes take effect at the next simulation step." },

                { m_Setting.GetOptionLabelLocaleID(nameof(JunctionRulesSettings.ExitGiveWay)), "Vehicles leaving buildings give way" },
                { m_Setting.GetOptionDescLocaleID(nameof(JunctionRulesSettings.ExitGiveWay)),
                    "On (default): a car, van, truck or bus leaving any building (a drive, a car park or a depot gate) waits at the exit until every road lane it crosses or merges into is clear: no vehicle on that lane, in the junction before it or on the road before that junction would reach the exit before it is out of the way, judged from the approaching vehicles' speed as with the Whole junction gap rule (a vehicle stopped by a red light, or by amber when it can stop, does not count). This works at every exit, boxed or not. At an exit you gave a yellow box, the car must also have room past the box (Cars obey yellow boxes): both must hold. Vehicles on the road are not held for it (apart from the yellow box rules). On-duty emergency vehicles leave as in the game. There is no time limit: an exit onto a road that never clears waits until it does. A vehicle turning into a building across traffic (a right turn in where cars drive on the left) also gives way, judged the same way with its whole length: it waits in its own lane before the yellow box (or, without a box, where it would leave its lane), never across the oncoming lane; a turn in that crosses no other lane does not wait. Off: vehicles leave and turn in as in the game. Works with either junction gap rule, only while Car driving is Junction Rules. Changes take effect at the next simulation step." },

                { m_Setting.GetOptionLabelLocaleID(nameof(JunctionRulesSettings.RoundaboutEntryRule)), "Roundabout entries give way and need room" },
                { m_Setting.GetOptionDescLocaleID(nameof(JunctionRulesSettings.RoundaboutEntryRule)),
                    "On (default): a car entering a roundabout waits at its give-way line until (1) no car on the roundabout would reach the point where it joins before it is in, judged as with the Whole junction gap rule, and (2) the roundabout lane just past that point has room for the whole car, as at a yellow box. Only cars entering wait: cars already on the roundabout are never held for them. The check looks only at the lane piece just past the join, not round the roundabout. A car that has waited 60 s in a row at one entry goes in as in the game, so a roundabout never locks on this rule. On-duty emergency vehicles enter as in the game. Off: roundabout entries as in the game. Only while Car driving is Junction Rules. Changes take effect at the next simulation step." },

                // JR-T-014d (G11) BEGIN
                { m_Setting.GetOptionLabelLocaleID(nameof(JunctionRulesSettings.PeopleGiveWayUnmarked)), "People give way at unmarked crossings" },
                { m_Setting.GetOptionDescLocaleID(nameof(JunctionRulesSettings.PeopleGiveWayUnmarked)),
                    "On (default): people crossing a road where there is no zebra and no signal (an unmarked crossing) have no right of way. They wait at the kerb until the approaching cars leave a safe gap: no car on the lanes they cross, or about to turn into them, would reach them before they are across plus one second, judged from the cars' speed and braking distance. Cars do not stop for people waiting at or walking up to an unmarked crossing, but a car always stops for a person already on the road. Zebras and signal crossings work as before. Off: as in the game (cars give way to people at unmarked crossings as at zebras). Only while Car driving is Junction Rules. Changes take effect at the next simulation step." },
                // JR-T-014d (G11) END

                // JR-T-047 (B2) BEGIN
                { m_Setting.GetOptionLabelLocaleID(nameof(JunctionRulesSettings.PeopleKeepAccessesClear)), "People keep building accesses clear" },
                { m_Setting.GetOptionDescLocaleID(nameof(JunctionRulesSettings.PeopleKeepAccessesClear)),
                    "On (default): people on a pavement do not block the way into or out of a building (a drive, a car park entrance or a depot gate; the whole width of the drive, not only the strip the car's path crosses). They wait before it while a car could reach it before they are across plus one second, or while a car stands at it waiting for the people crossing (people walking past wait at most 20 seconds, then as in the game), and they do not stop on it when the people ahead stand too close past it (they wait before it until there is room). A person who would wait on it (at a bus stop, in a queue or anywhere else) waits at the nearest free spot just beside it instead, on either side and on the same pavement (someone already standing on it steps off the nearer way; a family waits together; a waiter kept more than 20 seconds before it waits on their own side instead). Everyone else waits where the game puts them. From 1.6.3 they also keep out of the whole path the car will drive through: the full width of the car, including the swing of its turn, on the pavement and on footpaths and gate paths beside it, while a car is coming to the access or waiting at it (people walking past at most 20 seconds). From 1.6.7 that is the whole way the car drives from the road to its parking space, drop-off, garage or entrance (car park aisles and the turn into the bay included) and back out; at a pedestrian street the street itself stays the walkers'. Nobody already in the car's path is held there (someone on the drive's edge, not yet in the car's path, still waits for a car), and a car still always stops for a person in its way. Pets and other animals on foot follow the same rule, at their own speed. Zebras and other crossings are not changed. Off: as in the game. Works with either Car driving setting, but only when the version check passed at game start (see Status); otherwise it does nothing. Changes take effect at the next simulation step." },
                // JR-T-047 (B2) END

                { m_Setting.GetOptionLabelLocaleID(nameof(JunctionRulesSettings.Status)), "Status" },
                { m_Setting.GetOptionDescLocaleID(nameof(JunctionRulesSettings.Status)), "What runs now, the result of the version check made at game start, and whether the copy can run (set up at the first simulation step). Reopen the options page to refresh." },

                { m_Setting.GetOptionGroupLocaleID(JunctionRulesSettings.kBoxesGroup), "Yellow boxes" },
                { m_Setting.GetOptionLabelLocaleID(nameof(JunctionRulesSettings.ToggleBoxToolBinding)), "Yellow box tool shortcut" },
                { m_Setting.GetOptionDescLocaleID(nameof(JunctionRulesSettings.ToggleBoxToolBinding)), "Keyboard shortcut that opens and closes the yellow box tool (default Ctrl+Y)." },
                { m_Setting.GetBindingKeyLocaleID(JunctionRulesSettings.kToggleBoxToolAction), "Yellow box tool" },
                { m_Setting.GetBindingMapLocaleID(), "Junction Rules" },
                { m_Setting.GetOptionLabelLocaleID(nameof(JunctionRulesSettings.OpenBoxTool)), "Open / close the yellow box tool" },
                { m_Setting.GetOptionDescLocaleID(nameof(JunctionRulesSettings.OpenBoxTool)), "Same as the yellow box button at the top left of the screen and the shortcut. In the tool, point at a road junction, at a building or at the road in front of a building's car exit: what can take a box shows a thin outline of the box it would get (white: click adds the box; orange: click removes it). Right click or Esc leaves the tool. Boxes are saved with the city and painted at once. Junctions: road junctions with 3 or more road arms, also on highways, bridges, elevated roads and in tunnels (not roundabouts or level crossings); for a tunnel junction, switch the tool to the underground view (the game's underground button or elevation keys). Exits: each car exit of a building (its drive, car park or depot gate), away from junctions: one box per exit. Where a service building's own road meets a public road, that is a junction. How cars drive at the boxes: see Cars obey yellow boxes below." },
                { m_Setting.GetOptionLabelLocaleID(nameof(JunctionRulesSettings.YellowBoxMarkingMargin)), "Yellow box: gap to road markings (m)" },
                { m_Setting.GetOptionLabelLocaleID(nameof(JunctionRulesSettings.YellowBoxKerbClearance)), "Yellow box: gap to the kerb (m)" },
                { m_Setting.GetOptionDescLocaleID(nameof(JunctionRulesSettings.YellowBoxKerbClearance)), "How far every yellow box, border included, stays clear of the kerb (default 0.4 m). Box sides follow the kerb this far in; where a box cannot keep the gap there is no box. Boxes are redrawn once the slider stops moving, a few per frame." },
                { m_Setting.GetOptionDescLocaleID(nameof(JunctionRulesSettings.YellowBoxMarkingMargin)), "How far every yellow box edge stays clear of zebra stripes and stop / give-way lines, measured from the painted edge of the marking (default 0.5 m). Exit boxes keep the same gap from junction mouths. Boxes are redrawn once the slider stops moving, a few per frame." },
                { m_Setting.GetOptionLabelLocaleID(nameof(JunctionRulesSettings.HideMarkingsUnderBoxes)), "Hide road markings under yellow boxes" },
                { m_Setting.GetOptionDescLocaleID(nameof(JunctionRulesSettings.HideMarkingsUnderBoxes)), "On: the road's own markings inside a yellow box (lane lines, centre lines, arrows, painted speed numbers) are not drawn, so only the box hatch shows. Markings outside the box stay; on a divided road the box stops at the median, so the far side keeps its markings. Removing a box brings its markings back. Only the drawing changes: nothing is saved with the city and driving is not affected. Off (default): markings show through the box as before." },
                { m_Setting.GetOptionLabelLocaleID(nameof(JunctionRulesSettings.BoxObey)), "Cars obey yellow boxes" },
                { m_Setting.GetOptionDescLocaleID(nameof(JunctionRulesSettings.BoxObey)),
                    "On (default): at a junction or building car exit you gave a yellow box, a car does not drive into the box unless there is room for its whole length (trailers included) plus the room margin on its exit beyond the box. A queue that keeps moving counts as room (the same measure as Cars never stop on a zebra); a queue that stands does not. Cars already in the box drive on. Once a car may enter (its exit is not blocked), it drives as at any other junction: with the Whole junction gap rule it drives up to just before its first crossing with live traffic (lanes held by a red light do not count) and waits there, inside the box if that is where the crossing is; if its exit fills up while it waits there, it stays at that spot until there is room again. Exit blocked: it waits at the stop line (unless the same-exit-lane exception lets it in). At an exit box, cars on the main road do not stop inside the band in front of that exit, and cars leaving the building there wait until there is room past the band on their lane; cars turning in are not held. A building with several boxed exits: each exit's band counts on its own. Only the boxes you placed count. Off: the boxes are paint only. Changes take effect at the next simulation step." },
                { m_Setting.GetOptionLabelLocaleID(nameof(JunctionRulesSettings.BoxLookPast)), "Look past the car in front at a box" },
                { m_Setting.GetOptionDescLocaleID(nameof(JunctionRulesSettings.BoxLookPast)),
                    "On (default): a car about to drive into a yellow box looks at the whole stretch ahead, not only at the car right in front: every vehicle before, in and past the box, how fast they move and the free road beyond them. It expects each vehicle ahead, in and past the box, to stop where it actually will: a vehicle standing still, or moving at walking pace or slower (see Walking pace), stands where it is; a vehicle visibly braking (brake lights on over its last two updates) stops after its own stopping distance, from how fast it is slowing (never faster than that vehicle can brake); a vehicle moving and not braking keeps going and stops only behind a queue or vehicle it can see standing, or at a red light, packed nose to tail and never standing in another yellow box, on a zebra (except a signal zebra whose people have red) or in another junction; when that leaves room for its whole length (trailers included) plus the room margin past the box, it drives on instead of pausing at the line for the car in front to clear the box first. It judges only what a driver could see: within the driver's sight distance around it (default 200 m; nothing stopped or slow within sight: it goes), in a straight line from the driver: a vehicle hidden behind a building or behind a vehicle that blocks the view (default: lorries and buses; see What blocks the view) is not counted at all. Every vehicle it sees counts the same way, lorries and buses too, and also a vehicle it follows through the box: when that one stands or brakes to a stop where the car would have no room past the box, the car waits at the line. On a bend it can see past a lorry to the vehicles beyond it. A vehicle that keeps going keeps going whether or not the road past it is in view: road the driver cannot see counts as free. When that is not clear (a standing queue or a red light that leaves no room), it waits at the line as before; it still never stops inside the box for traffic. People on the box's exit zebra: when they are all walking across and the road past the box has room for the car's whole length now and the car fits between the entry zebra and the exit zebra, the car may drive in and wait just before the zebra (never on it); when someone stands on the zebra in the car's way, or there is no room, it waits at the line. Off: a car enters only when the room past the box is free now, and people on the exit zebra are handled as in 1.0.1." },
                { m_Setting.GetOptionLabelLocaleID(nameof(JunctionRulesSettings.BoxLookAheadMetres)), "Driver's sight distance (m)" },
                { m_Setting.GetOptionDescLocaleID(nameof(JunctionRulesSettings.BoxLookAheadMetres)), "How far around the front of their vehicle drivers see. A driver deciding whether to give way, or whether there is room past a yellow box, counts only the vehicles it can see: within this distance, on a straight line from the front of its vehicle that passes no building and no vehicle that blocks the view (see What blocks the view). This distance limits every give-way as well as the box: a car further away or hidden is not waited for until it comes into view; a vehicle on the conflict or within 10 m of it always counts. Default 200 m. Shorter: drivers take gaps and enter boxes more readily; longer: they also wait for cars further away. Changes take effect at the next simulation step." },
                { m_Setting.GetOptionLabelLocaleID(nameof(JunctionRulesSettings.BoxWalkingPaceKmh)), "Walking pace (km/h)" },
                { m_Setting.GetOptionDescLocaleID(nameof(JunctionRulesSettings.BoxWalkingPaceKmh)), "A seen vehicle this slow or slower counts as standing (with Look past the car in front at a box). A vehicle ahead that the driver sees moving at walking pace or slower, braking or not, counts as standing where it is, whatever its size: before, in or past the box, and the vehicles before it are packed behind it. Faster than this, it counts where it will actually stop: a vehicle braking for two updates in a row stops after its own stopping distance, one only easing off for a bend or to a lower speed keeps going. Default 5 km/h; 0 = off (only a vehicle that has stopped counts as standing). Higher: cars wait at the line behind slow queues more often; lower: they count on a slow queue to keep moving. Changes take effect at the next simulation step." },
                { m_Setting.GetOptionLabelLocaleID(nameof(JunctionRulesSettings.BoxViewBlockers)), "What blocks the view" },
                { m_Setting.GetOptionDescLocaleID(nameof(JunctionRulesSettings.BoxViewBlockers)), "Which vehicles hide what lies behind them from a driver, wherever they drive (when giving way, leaving a building and before a yellow box or a zebra). A vehicle is seen when the straight line from the front of the driver's vehicle to its front or its rear passes no building and no vehicle that hides it; a hidden vehicle is not counted. Vehicles come in four sizes: bicycles, scooters and motorbikes; cars (taxis, police cars and other car-sized vehicles); vans and small trucks (a tall trailer or caravan behind a car counts as a van); buses and big trucks (lorries, articulated lorries, fire engines, garbage trucks). A vehicle hides another only when it is at least as big as both the driver's vehicle and the vehicle behind it: a van hides a car from a car driver but nothing from a bus driver, a car never hides a van or a bus, and bicycles, scooters and motorbikes never hide anything. Every trailer hides with its own size; a vehicle's own trailer never hides anything from its driver. Large vehicles only (default): only buses and big trucks hide anything. All vehicles: cars, vans and big vehicles all hide, by the same size rule. This decides only what is hidden: every vehicle the driver sees, whatever its size, is judged the same way (where it will stop). A red light ahead is always seen. Changes take effect at the next simulation step." },
                { m_Setting.GetOptionLabelLocaleID(nameof(JunctionRulesSettings.BuildingShadowInset)), "Building shadow inset (m)" },
                { m_Setting.GetOptionDescLocaleID(nameof(JunctionRulesSettings.BuildingShadowInset)), "How much of a building's plot does not block a driver's view (when giving way and before a yellow box): the area a building hides is its plot made smaller by this distance on every side, so front gardens, forecourts and yards near the road are seen across. A plot no wider or deeper than twice this distance hides nothing. Default 2 m; 0 m: the whole plot blocks the view. Changes take effect at the next simulation step." },
                { m_Setting.GetEnumValueLocaleID(BoxViewBlockers.LargeVehicles), "Large vehicles only" },
                { m_Setting.GetEnumValueLocaleID(BoxViewBlockers.AllVehicles), "All vehicles" },
                { m_Setting.GetOptionLabelLocaleID(nameof(JunctionRulesSettings.NoParkingInBoxes)), "No parking in yellow boxes" },
                { m_Setting.GetOptionDescLocaleID(nameof(JunctionRulesSettings.NoParkingInBoxes)),
                    "On (default): no car parks inside a yellow box you placed (junction or building exit box), even where the road has kerbside parking. Every parking space that overlaps a box is closed the way the game closes spaces in front of a driveway: new cars do not choose it and a car arriving there looks for another space. Cars already parked in the box drive off normally when they leave. Removing a box, or turning this off, opens the spaces again. Nothing extra is saved with the city: a save loaded without the mod has all its parking. Off: cars may park in boxes as before." },
                { m_Setting.GetOptionGroupLocaleID(JunctionRulesSettings.kZipperGroup), "Zipper merge" },
                { m_Setting.GetOptionLabelLocaleID(nameof(JunctionRulesSettings.ZipperOn)), "Zipper merge" },
                { m_Setting.GetOptionDescLocaleID(nameof(JunctionRulesSettings.ZipperOn)), "Off (default): zipper connections stay saved with the city but do nothing; cars merge as the game does. On: where you placed a zipper with the zipper tool (two or more lanes merging into one), the cars of those lanes go into the target lane in order of how close they are to the merge point (no car overtakes another; cars side by side take turns), and each car is eased off early to keep the minimum gap behind the car in front of it instead of braking at the merge. Traffic lights at the merge still decide first; between the linked lanes the zip turn replaces their STOP/YIELD sign priority. Works only while Car driving is set to the Junction Rules copy. Changes take effect at the next simulation step." },
                { m_Setting.GetOptionLabelLocaleID(nameof(JunctionRulesSettings.ZipperShowMergeArrows)), "Show merge arrows" },
                { m_Setting.GetOptionDescLocaleID(nameof(JunctionRulesSettings.ZipperShowMergeArrows)), "On (default): while the zipper merge is on, every working zipper gets the game's own curved merge arrows painted on its merging lanes, from just before the merge point back to that zipper's look-up distance, a set distance apart (both set per zipper in the zipper tool), alternating between the lanes so drivers see they take turns. Also on bridges and in tunnels. The arrows are only drawn, never saved: they go away when you remove the zipper, switch this or the zipper off, or remove the mod. Off: no arrows." },
                { m_Setting.GetOptionLabelLocaleID(nameof(JunctionRulesSettings.ZipperHideMergeLine)), "Hide the lane line in zipper merges" },
                { m_Setting.GetOptionDescLocaleID(nameof(JunctionRulesSettings.ZipperHideMergeLine)), "On (default): while the zipper merge is on, the game's dashed lane line between the merging lanes is not drawn inside the junction where they merge, so the taper is open road as in real zip merges. Edge lines, centre lines, the line next to a lane that does not merge and everything on the road before the junction stay. Also on bridges and in tunnels. Only the drawing changes, nothing is saved: the line comes back when you remove the zipper, switch this or the zipper off, or remove the mod. Off: the game's line as usual." },
                { m_Setting.GetOptionLabelLocaleID(nameof(JunctionRulesSettings.ZipperUseGameGap)), "Use the game's following distance" },
                { m_Setting.GetOptionDescLocaleID(nameof(JunctionRulesSettings.ZipperUseGameGap)), "On (default): a merging car makes room behind the car in front of it in the merge order, nearest the merge first, one car from each lane in turn: it aims for the distance the game's closest-following drivers keep in one lane (close when queuing, longer at speed) where there is room to open it gently, and never less than the distance from which it could still stop without hitting that car. Off: it aims for the fixed Minimum gap below instead. Either way each car slows only as much as it needs to, starting early and gently, never harder than Strongest braking for merging, and speeds up again as soon as it can; it stops only when the merge is blocked." },
                { m_Setting.GetOptionLabelLocaleID(nameof(JunctionRulesSettings.ZipperMinGapMetres)), "Minimum gap (m)" },
                { m_Setting.GetOptionDescLocaleID(nameof(JunctionRulesSettings.ZipperMinGapMetres)), "The space, bumper to bumper, that a merging car keeps behind the car in front of it in the merge order, also when that car is in the other lane. Default 5 m (0.5 to 15 m). Used only when \"Use the game's following distance\" is off. Larger: calmer merges, fewer cars per minute; smaller: tighter merges. Cars following on the same lane keep their own distance." },
                { m_Setting.GetOptionLabelLocaleID(nameof(JunctionRulesSettings.ZipperEasingRate)), "Strongest braking for merging (m/s²)" },
                { m_Setting.GetOptionDescLocaleID(nameof(JunctionRulesSettings.ZipperEasingRate)), "Each merging car works out the highest speed at which it still drops in behind the car in front of it with room to spare, and eases to it over about a second: a small correction is soft, a bigger one firmer, but never harder than this. Default 2.5 m/s² (1 to 3); the default stays below hard braking (about 3 m/s², the top of the range). Lower: softer, but cars that meet late may have to stop more often; higher: firmer late corrections. Settings saved with the old default Easing rate of 1.2 move to the new default once." },
                { m_Setting.GetOptionLabelLocaleID(nameof(JunctionRulesSettings.ZipperTurnTimeoutSeconds)), "Turn timeout (s)" },
                { m_Setting.GetOptionDescLocaleID(nameof(JunctionRulesSettings.ZipperTurnTimeoutSeconds)), "How long a lane keeps its turn while its next car does not come (stopped, or far away); then the turn passes on. Default 8 s." },
                { m_Setting.GetOptionLabelLocaleID(nameof(JunctionRulesSettings.ZipperLogTurns)), "Log every turn change" },
                { m_Setting.GetOptionDescLocaleID(nameof(JunctionRulesSettings.ZipperLogTurns)), "Writes each zipper's turn changes and lane scans to the mod log (throttled). Default off." },
                { m_Setting.GetOptionLabelLocaleID(nameof(JunctionRulesSettings.ZipperStatus)), "Zipper status" },
                { m_Setting.GetOptionDescLocaleID(nameof(JunctionRulesSettings.ZipperStatus)), "Off or on, how many zippers are saved and active, turn changes and cars eased. Reopen the options page to refresh." },
                { m_Setting.GetOptionLabelLocaleID(nameof(JunctionRulesSettings.ToggleZipperToolBinding)), "Zipper tool shortcut" },
                { m_Setting.GetOptionDescLocaleID(nameof(JunctionRulesSettings.ToggleZipperToolBinding)), "Keyboard shortcut that opens and closes the zipper tool (default Ctrl+M)." },
                { m_Setting.GetBindingKeyLocaleID(JunctionRulesSettings.kToggleZipperToolAction), "Zipper merge tool" },
                { m_Setting.GetOptionLabelLocaleID(nameof(JunctionRulesSettings.OpenZipperTool)), "Open the zipper tool" },
                { m_Setting.GetOptionDescLocaleID(nameof(JunctionRulesSettings.OpenZipperTool)), "Same as the zipper button at the top left of the screen and the shortcut. In the tool, click a junction: blue dots mark the lanes coming in, orange dots the lanes going out. Click a blue dot, then an orange dot to link them (a magenta line follows the mouse); click the same pair again to remove the link (shown red first). Right click steps back; Esc leaves the tool. Two or more lanes linked into one lane make a zipper; a single link is drawn thin and dashed and does nothing. The tool never adds or changes lanes and is separate from the Traffic mod. Zippers are saved with the city; a link whose lanes are gone is kept and drawn dim red dashed, never deleted. Each zipper has its own look-up distance (how far before the merge cars start taking turns, also how far back the merge arrows go) and arrow interval: the selected zipper (the first one, or click its orange dot) shows them in a small panel; type a number and press Enter, or use the Up/Down keys or the mouse wheel over a field (Shift: 1 m steps). Its zone is drawn as a wide faint band." },
                { m_Setting.GetOptionGroupLocaleID(JunctionRulesSettings.kPaintGroup), "Yellow box paint test (stage 3 probe)" },
                { m_Setting.GetOptionLabelLocaleID(nameof(JunctionRulesSettings.YellowBoxPaintTest)), "Yellow box paint test" },
                { m_Setting.GetOptionDescLocaleID(nameof(JunctionRulesSettings.YellowBoxPaintTest)),
                    "Off (default): nothing runs. On: paints UK yellow boxes on the junctions listed in the test list file (ModsData/JunctionRules/paint-test.json) with the game's own surface paint. Purely visual: nothing is saved in the city, no road or node is changed, cars drive exactly as before. Switch this off and the boxes are gone at once; after deleting the list file press Refresh to clear them while the test is on. If anything fails, the mod log says what and painting stays off until the game restarts. See PROBE-STAGE3-PAINT.md." },
                { m_Setting.GetOptionLabelLocaleID(nameof(JunctionRulesSettings.PaintMode)), "Yellow box paint test: what to draw" },
                { m_Setting.GetOptionDescLocaleID(nameof(JunctionRulesSettings.PaintMode)), "Box (default): border line plus criss-cross lines. Plain fill: the whole box area in plain colour (to see the shape without the lines). Outline only: just the border line (to check it against the kerbs and the arm mouths)." },
                { m_Setting.GetEnumValueLocaleID(BoxPaintMode.Hatch), "Box (border + criss-cross)" },
                { m_Setting.GetEnumValueLocaleID(BoxPaintMode.PlainFill), "Plain fill" },
                { m_Setting.GetEnumValueLocaleID(BoxPaintMode.OutlineOnly), "Outline only" },
                { m_Setting.GetOptionLabelLocaleID(nameof(JunctionRulesSettings.PaintLayers)), "Yellow box paint test: paint onto" },
                { m_Setting.GetOptionDescLocaleID(nameof(JunctionRulesSettings.PaintLayers)), "Which surfaces take the paint. Roads (default): the road surface only. Roads + Other: also poles and signs (seen live 15 Nov 2026); try it only if the box does not show on some junctions or decks. Everything but vehicles: what the G87 junction box surface uses; it can also paint the ground (debug comparison only)." },
                { m_Setting.GetEnumValueLocaleID(BoxPaintLayers.Roads), "Roads" },
                { m_Setting.GetEnumValueLocaleID(BoxPaintLayers.RoadsAndOther), "Roads + Other" },
                { m_Setting.GetEnumValueLocaleID(BoxPaintLayers.AllButVehicles), "Everything but vehicles (G87 value)" },
                { m_Setting.GetOptionLabelLocaleID(nameof(JunctionRulesSettings.PaintRefresh)), "Refresh test list" },
                { m_Setting.GetOptionDescLocaleID(nameof(JunctionRulesSettings.PaintRefresh)), "Read the test list file again and redraw every box (after you edit the file)." },
                { m_Setting.GetOptionLabelLocaleID(nameof(JunctionRulesSettings.PaintAddCameraJunction)), "Add junction at camera centre" },
                { m_Setting.GetOptionDescLocaleID(nameof(JunctionRulesSettings.PaintAddCameraJunction)), "Adds the junction the camera looks at (the nearest junction node, one with 3 or more road arms, within 8 m of the screen centre line, nearest to the camera, so a deck wins over the ground below) to the test list file and paints it. Only writes the list file; nothing in the city changes. The paint test must be on." },
                { m_Setting.GetOptionLabelLocaleID(nameof(JunctionRulesSettings.PaintLogCost)), "Log paint cost now" },
                { m_Setting.GetOptionDescLocaleID(nameof(JunctionRulesSettings.PaintLogCost)), "Writes the paint cost line (draw time per frame, edit check time, rebuilds) to the mod log now. It is also written every 30 seconds while boxes are painted." },
                { m_Setting.GetOptionLabelLocaleID(nameof(JunctionRulesSettings.PaintStatus)), "Paint test status" },
                { m_Setting.GetOptionDescLocaleID(nameof(JunctionRulesSettings.PaintStatus)), "Off, on (how many junctions are painted), or failed (what failed; restart the game to try again). Reopen the options page to refresh." },

                { m_Setting.GetOptionLabelLocaleID(nameof(JunctionRulesSettings.ExitTrace)), "Exit trace (log)" },
                { m_Setting.GetOptionDescLocaleID(nameof(JunctionRulesSettings.ExitTrace)), "Writes one line to the mod log for each vehicle leaving a building or a parking space: when it starts waiting at the exit and when it joins the road. Each line names the vehicle, the building, the way out (lot, gate, spawn point, building or kerbside parking, building road, drive), the decision (wait or go, and why) and whether the exit has a yellow box. 0.4.8 compact: every notable event (let out without a full judgement, held 25 s+, standing on the road after leaving), a sample of 6 normal events a minute and one summary line a minute; at most 20 lines a second. Needs Vehicles leaving buildings give way and the Junction Rules copy. Default off (developer option). Changes take effect at the next simulation step." },
                { m_Setting.GetOptionLabelLocaleID(nameof(JunctionRulesSettings.DebugTiming)), "Log navigation timing" },
                { m_Setting.GetOptionDescLocaleID(nameof(JunctionRulesSettings.DebugTiming)), "Every 1024 simulation frames, write the timing of the running car-navigation job (game's own or copy, measured the same way) and the simulation rate to the mod log; the copy's line also names the junction gap rule that ran and its stage 2 counters. Off: nothing is measured. Only available when the version check passed at game start." },

                { m_Setting.GetOptionLabelLocaleID(nameof(JunctionRulesSettings.SkipCodeHashCheck)), "Skip code hash check (probe aid)" },
                { m_Setting.GetOptionDescLocaleID(nameof(JunctionRulesSettings.SkipCodeHashCheck)), "Only if the mod log says the game version matches but the code hash does not: lets the copy run anyway. The game version must still match. Read at game start: restart the game after changing it." },

                { m_Setting.GetOptionLabelLocaleID(nameof(JunctionRulesSettings.WatchCameraJunction)), "Watch the junction at camera centre (log)" },
                { m_Setting.GetOptionDescLocaleID(nameof(JunctionRulesSettings.WatchCameraJunction)), "Debug: picks the junction the camera looks at (the nearest junction node, one with 3 or more road arms, within 8 m of the screen centre line, nearest to the camera; boxed or not) and writes every car standing there to the mod log: the car, what the game says it waits for (the vehicle or the kind of wait), the lane it is on and which rule holds it (a Junction Rules rule or the game's own). At most one line per car and reason every 512 steps and 20 lines per 256 steps; the rest is counted. Only while the Junction Rules copy drives. Nothing in the city changes. Off until pressed; a load stops it." },
                { m_Setting.GetOptionLabelLocaleID(nameof(JunctionRulesSettings.WatchStop)), "Stop watching the junction" },
                { m_Setting.GetOptionDescLocaleID(nameof(JunctionRulesSettings.WatchStop)), "Stops the junction watch log." },
            };
        }

        public void Unload() { }
    }
}
