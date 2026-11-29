/*!
 * Cities: Skylines II UI Module
 *
 * Id: JunctionRules
 * Author: Junction Rules
 * Version: 1.12.0
 * Dependencies:
 */
// Junction Rules 0.4.0-probe (JR-T-007): yellow box tool button, top left of the city screen.
// Hand-written UI module (no bundler): uses the game's globals the way built mods do (window.React, window["cs2/api"],
// window["cs2/ui"]; see e.g. Traffic.mjs: Button variant "floating" appended to "GameTopLeft").
// C# side: JunctionRules/Boxes/YellowBoxUISystem.cs (trigger "JunctionRules"."toggleBoxTool", value "boxToolActive").
// 1.10.0 (JR-T-067): zipper merge tool button next to it; C# side JunctionRules/Zipper/ZipperUISystem.cs
// (trigger "JunctionRules"."toggleZipperTool", value "zipperToolActive").
// 1.12.0 (JR-T-084): the zipper panel while the tool has a zipper selected: the game's own DraggablePanel with two of
// the game's own TextInput fields (look-up distance, arrow interval). TextInput stops key events and holds the game's
// input blocker while focused, so typing never reaches game hotkeys; Enter blurs it. Type + Enter/blur commits
// (clamped); Up/Down keys and the mouse wheel over a field step it in C# (ZipperLimits: 10 m / 5 m, Shift 1 m).
const Modding = window["cs2/modding"];
const React = window.React;
const Api = window["cs2/api"];
const Ui = window["cs2/ui"];

const ICON = "data:image/svg+xml;utf8," + encodeURIComponent(
    '<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 32 32">' +
    '<rect x="4" y="4" width="24" height="24" fill="none" stroke="#f5c400" stroke-width="2.5"/>' +
    '<path d="M4 12 L12 4 M4 20 L20 4 M4 28 L28 4 M12 28 L28 12 M20 28 L28 20 M12 4 L28 20 M4 4 L28 28 M4 12 L20 28 M4 20 L12 28 M20 4 L28 12" stroke="#f5c400" stroke-width="1.5"/>' +
    '</svg>');

const activeBinding = Api && Api.bindValue ? Api.bindValue("JunctionRules", "boxToolActive", false) : null;

function YellowBoxButton() {
    const active = activeBinding && Api.useValue ? Api.useValue(activeBinding) : false;
    const onSelect = () => { if (Api && Api.trigger) Api.trigger("JunctionRules", "toggleBoxTool"); };
    if (Ui && Ui.Button) {
        return React.createElement(Ui.Button, {
            src: ICON,
            variant: "floating",
            selected: !!active,
            tooltipLabel: "Yellow box tool (Junction Rules)",
            onSelect: onSelect,
        });
    }
    return React.createElement("button", { onClick: onSelect, title: "Yellow box tool (Junction Rules)" }, "YB");
}

const ZIPPER_ICON = "data:image/svg+xml;utf8," + encodeURIComponent(
    '<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 32 32">' +
    '<path d="M8 4 L8 12 L16 20 L16 28 M24 4 L24 12 L16 20" fill="none" stroke="#ffd100" stroke-width="2.5" stroke-linejoin="round"/>' +
    '<path d="M6 8 L10 8 M22 8 L26 8 M14 24 L18 24" stroke="#ffd100" stroke-width="1.5"/>' +
    '</svg>');

const zipperActiveBinding = Api && Api.bindValue ? Api.bindValue("JunctionRules", "zipperToolActive", false) : null;

function ZipperButton() {
    const active = zipperActiveBinding && Api.useValue ? Api.useValue(zipperActiveBinding) : false;
    const onSelect = () => { if (Api && Api.trigger) Api.trigger("JunctionRules", "toggleZipperTool"); };
    if (Ui && Ui.Button) {
        return React.createElement(Ui.Button, {
            src: ZIPPER_ICON,
            variant: "floating",
            selected: !!active,
            tooltipLabel: "Zipper merge tool (Junction Rules)",
            onSelect: onSelect,
        });
    }
    return React.createElement("button", { onClick: onSelect, title: "Zipper merge tool (Junction Rules)" }, "ZM");
}

function gameModule(path, name) {
    try { return Modding && Modding.getModule ? Modding.getModule(path, name) : null; } catch (e) { return null; }
}

const PANEL = "game-ui/common/panel/draggable-panel/draggable-panel.tsx";
const TEXT_INPUT = "game-ui/common/input/text/text-input.tsx";
const FIELD_STYLE = "game-ui/editor/widgets/item/editor-item.module.scss";

function bind(name, fallback) { return Api && Api.bindValue ? Api.bindValue("JunctionRules", name, fallback) : null; }
function use(binding, fallback) { return binding && Api.useValue ? Api.useValue(binding) : fallback; }
function call(name, ...args) { if (Api && Api.trigger) Api.trigger("JunctionRules", name, ...args); }

const zipperSelectedBinding = bind("zipperSelected", false);
const zipperLabelBinding = bind("zipperSelectedLabel", "");
const zipperLookBinding = bind("zipperLookAhead", 0);
const zipperIntervalBinding = bind("zipperArrowInterval", 0);
const zipperLookMinBinding = bind("zipperLookAheadMin", 50);
const zipperLookMaxBinding = bind("zipperLookAheadMax", 250);
const zipperIntervalMinBinding = bind("zipperArrowIntervalMin", 10);
const zipperIntervalMaxBinding = bind("zipperArrowIntervalMax", 100);

/** Typed text -> whole metres within [min, max], or null when it is not a number (the field then shows the saved value). */
function parseMetres(text, min, max) {
    const n = parseInt(String(text).trim(), 10);
    if (isNaN(n)) return null;
    return Math.min(max, Math.max(min, n));
}

/** One numeric field: label, the game's TextInput (controlled), unit. */
function ZipperField(props) {
    const TextInput = gameModule(TEXT_INPUT, "TextInput");
    const style = gameModule(FIELD_STYLE, "classes") || {};
    const [draft, setDraft] = React.useState(null);
    const commit = () => {
        if (draft === null) return;
        const v = parseMetres(draft, props.min, props.max);
        setDraft(null);
        if (v !== null && v !== props.value) call(props.setTrigger, v);
    };
    const step = (direction, fine) => {
        // a typed value goes first, so the step starts from it
        if (draft !== null) {
            const v = parseMetres(draft, props.min, props.max);
            if (v !== null) call(props.setTrigger, v);
            setDraft(null);
        }
        call(props.stepTrigger, direction, !!fine);
    };
    const onKeyDown = (e) => {
        const up = e.keyCode === 38 || e.key === "ArrowUp";
        const down = e.keyCode === 40 || e.key === "ArrowDown";
        if (!up && !down) return;
        if (e.preventDefault) e.preventDefault();
        step(up ? 1 : -1, e.shiftKey);
    };
    const onWheel = (e) => {
        if (!e.deltaY) return;
        if (e.preventDefault) e.preventDefault();
        if (e.stopPropagation) e.stopPropagation();
        step(e.deltaY < 0 ? 1 : -1, e.shiftKey);
    };
    // React's wheel listener is passive (preventDefault ignored): add a native non-passive one so the camera does not zoom
    const rowRef = React.useRef(null);
    const wheelRef = React.useRef(onWheel);
    wheelRef.current = onWheel;
    React.useEffect(() => {
        const el = rowRef.current;
        if (!el || !el.addEventListener) return undefined;
        const h = (e) => wheelRef.current(e);
        el.addEventListener("wheel", h, { passive: false });
        return () => el.removeEventListener("wheel", h);
    }, []);
    React.useEffect(() => () => call("zipperFieldFocus", false), []);
    const text = draft !== null ? draft : String(props.value);
    const input = TextInput
        ? React.createElement(TextInput, {
            value: text, className: style.input, vkTitle: props.label, selectAllOnFocus: true,
            onChange: (e) => setDraft(e.target.value), onFocus: () => call("zipperFieldFocus", true),
            onBlur: () => { commit(); call("zipperFieldFocus", false); }, onKeyDown: onKeyDown,
        })
        : React.createElement("span", null, text);
    return React.createElement("div", { className: style.row, ref: rowRef, title: props.tooltip },
        React.createElement("div", { className: style.label }, props.label),
        React.createElement("div", { className: style.control, style: { display: "flex", flexDirection: "row", alignItems: "center" } },
            input, React.createElement("span", { style: { marginLeft: "6rem" } }, "m")));
}

function ZipperPanel() {
    const active = use(zipperActiveBinding, false);
    const selected = use(zipperSelectedBinding, false);
    const label = use(zipperLabelBinding, "");
    const look = use(zipperLookBinding, 0);
    const interval = use(zipperIntervalBinding, 0);
    const lookMin = use(zipperLookMinBinding, 50), lookMax = use(zipperLookMaxBinding, 250);
    const intervalMin = use(zipperIntervalMinBinding, 10), intervalMax = use(zipperIntervalMaxBinding, 100);
    const Panel = gameModule(PANEL, "DraggablePanel");
    if (!active || !selected || !Panel) return null;
    const how = "Type a number and press Enter, or use the Up/Down keys or the mouse wheel over a field (Shift: 1 m steps).";
    const body = React.createElement("div", { style: { width: "300rem", padding: "6rem 10rem 8rem", color: "white", fontSize: "13rem" } },
        React.createElement("div", { style: { marginBottom: "6rem" } }, label),
        React.createElement(ZipperField, {
            label: "Look-up distance", value: look, min: lookMin, max: lookMax,
            setTrigger: "setZipperLookAhead", stepTrigger: "stepZipperLookAhead",
            tooltip: "How far before the merge cars start taking turns; also how far back the merge arrows go.",
        }),
        React.createElement(ZipperField, {
            label: "Arrow interval", value: interval, min: intervalMin, max: intervalMax,
            setTrigger: "setZipperArrowInterval", stepTrigger: "stepZipperArrowInterval",
            tooltip: "Distance between two merge arrows on one lane.",
        }),
        React.createElement("div", { style: { opacity: 0.75, fontSize: "11rem", marginTop: "6rem" } }, how));
    return React.createElement(Panel, {
        header: "Zipper",
        initialPosition: { x: 0.02, y: 0.3 },
        onClose: () => call("toggleZipperTool"),
    }, body);
}

export const register = (moduleRegistry) => {
    if (!React || !moduleRegistry || !moduleRegistry.append) {
        console.error("[JunctionRules] cannot register the yellow box tool button");
        return;
    }
    moduleRegistry.append("GameTopLeft", YellowBoxButton);
    moduleRegistry.append("GameTopLeft", ZipperButton);
    moduleRegistry.append("Game", ZipperPanel);
};

export const hasCSS = false;
export default register;
