/*!
 * Cities: Skylines II UI Module
 *
 * Id: JunctionRules
 * Author: Junction Rules
 * Version: 0.4.0
 * Dependencies:
 */
// Junction Rules 0.4.0-probe (JR-T-007): yellow box tool button, top left of the city screen.
// Hand-written UI module (no bundler): uses the game's globals the way built mods do (window.React, window["cs2/api"],
// window["cs2/ui"]; see e.g. Traffic.mjs: Button variant "floating" appended to "GameTopLeft").
// C# side: JunctionRules/Boxes/YellowBoxUISystem.cs (trigger "JunctionRules"."toggleBoxTool", value "boxToolActive").
// 1.10.0 (JR-T-067): zipper merge tool button next to it; C# side JunctionRules/Zipper/ZipperUISystem.cs
// (trigger "JunctionRules"."toggleZipperTool", value "zipperToolActive").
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

export const register = (moduleRegistry) => {
    if (!React || !moduleRegistry || !moduleRegistry.append) {
        console.error("[JunctionRules] cannot register the yellow box tool button");
        return;
    }
    moduleRegistry.append("GameTopLeft", YellowBoxButton);
    moduleRegistry.append("GameTopLeft", ZipperButton);
};

export const hasCSS = false;
export default register;
