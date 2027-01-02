<p align="center">
  <img src="icon.png" alt="Home Assistant logo" width="128">
</p>

<h1 align="center">Home Assistant for LoupixDeck</h1>

<p align="center">
  <a href="https://github.com/Vencite/LoupixDeck.Plugin.HomeAssistant/releases"><img src="https://img.shields.io/github/v/release/Vencite/LoupixDeck.Plugin.HomeAssistant?style=flat-square&label=version&color=18bcf2" alt="Latest version"></a>
  <a href="https://github.com/RadiatorTwo/LoupixDeck"><img src="https://img.shields.io/badge/LoupixDeck-1.72%2B-2a2a32?style=flat-square" alt="LoupixDeck 1.72 or later"></a>
  <img src="https://img.shields.io/badge/platform-Windows%20%7C%20Linux-2a2a32?style=flat-square" alt="Windows and Linux">
  <a href="https://github.com/Vencite/LoupixDeck.Plugin.HomeAssistant/actions/workflows/ci.yml"><img src="https://img.shields.io/github/actions/workflow/status/Vencite/LoupixDeck.Plugin.HomeAssistant/ci.yml?branch=main&style=flat-square&label=CI" alt="CI status"></a>
  <a href="LICENSE"><img src="https://img.shields.io/badge/license-MIT-2a2a32?style=flat-square" alt="MIT license"></a>
</p>

Control your home from the keys and dials of your [LoupixDeck](https://github.com/RadiatorTwo/LoupixDeck).

Lights, blinds, heating, locks and sensors show their live state on the deck. Press a key to switch something, turn a dial to dim a light.

![A lamp is turned on and dimmed, then a movie night script changes the room](docs/images/deck.webp)

The plugin finds your entities by itself and sorts them by area. It connects straight to your Home Assistant, without extra add-ons.

**Jump to:** [Install](#install) · [Connect](#connect-to-home-assistant) · [Add controls](#add-controls) · [Change the look](#change-the-look) · [Something doesn't work?](#something-doesnt-work)

## Install

You need LoupixDeck 1.72.0 or later and a Home Assistant that your computer can reach.

1. In LoupixDeck, open the Plugins window and install **Home Assistant** from the store. You can also download the ZIP from [Releases](https://github.com/Vencite/LoupixDeck.Plugin.HomeAssistant/releases) and install it there.
2. Turn the plugin on for your deck. Restart LoupixDeck if it asks you to.

## Connect to Home Assistant

1. In Home Assistant, open your profile, then **Security**.
2. Create a **Long-Lived Access Token** and copy it.
3. In LoupixDeck, open the settings of the Home Assistant plugin.
4. Enter the address of your Home Assistant and the token, then save.
5. Press **Test Connection**.

The token stays in the plugin settings. Never put it in the options of a key.

## Add controls

Open the command picker and go to **Home Assistant > Area > Entity type > Entity > Action**. You see only the actions your device can do.

| Entity | What you can do |
| --- | --- |
| Light | On, off, toggle, brightness |
| Switch, input boolean | On, off, toggle |
| Climate | Temperature, mode, vertical and horizontal swing |
| Cover | Open, close, stop, position |
| Fan | Power and speed |
| Media player | Playback and volume |
| Lock | Lock and unlock |
| Sensor | See the live value with its unit |
| Scene, script, button | Activate, run, press |

Some more things to try:

- **Controls folder** opens a page on the deck with all controls of one device. For lights with adjustable white it has warm, medium and cool presets.
- **Brightness** is for a dial. Turn to change it in 5 percent steps, press to turn the light on or off.
- **Connection status** shows if Home Assistant is connected and when the last update came.

## Change the look

The icon, name and state are separate layers. You can move, resize, recolor or hide each one in the button editor. The icon still follows Home Assistant.

| Option | What it does |
| --- | --- |
| `Label` | Your own name, or `auto` for the name from Home Assistant |
| `Icon` | An MDI icon such as `mdi:television`, or `auto` for the icon from Home Assistant |
| `IconColor` | Your own icon color, as `#RRGGBB` |
| `CaptionSize` | Size of the text inside a controls folder |

### Custom button

Choose **Home Assistant > Custom button** to pick an entity from a list and set different icons and colors for on and off. Turn on **Toggle on press** for lights, switches, fans, groups, automations, humidifiers, input booleans or sirens.

On, Off and Unavailable each have their own layers. To use the LoupixDeck symbol picker, turn off **Show icon** and add a Symbol layer. An indicator layer can show the brightness of a light or the target temperature of a thermostat.

## For advanced users

<details>
<summary><b>Call any Home Assistant service</b></summary>

The `Call Service` command is available as an escape hatch for actions that do not have a dedicated control.

The current command shape is:

```text
HomeAssistant.CallService(Domain,Service,EntityId,ServiceData,Target)
```

`ServiceData` and `Target` are URI-escaped JSON objects. Use `none` when a positional value should be omitted.

Example for setting a light to 50 percent brightness:

```text
HomeAssistant.CallService(light,turn_on,light.example,%7B%22brightness_pct%22%3A50%7D,none)
```

Existing simple calls with domain, service and entity remain supported.

</details>

## Something doesn't work?

- **A key shows only an icon.** It was added before version 1.0.1. Add it again to get the name and state.
- **Something covers the key.** Older keys keep their saved layers. Hide or remove the old Text or Symbol layer.
- **The icon is a dashed square.** LoupixDeck doesn't know this icon name. Clear the option to get the automatic icon.
- **The icon is different than on my dashboard.** Icons set on a dashboard card work only on that dashboard. Set the icon on the entity instead.
- **A custom label breaks the key.** Don't use commas, parentheses or semicolons in labels.

## License

[MIT](LICENSE). To build the plugin yourself, see [DEVELOPMENT.md](DEVELOPMENT.md). The Home Assistant logo has its own [license and attribution](LICENSES/home-assistant-logo.md).

The animation is drawn with the plugin's own code. The home in it is made up, and the keys have a dark gray background set in LoupixDeck.

Developed with AI assistance.
