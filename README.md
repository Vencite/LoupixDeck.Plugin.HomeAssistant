# Home Assistant for LoupixDeck

Control Home Assistant directly from [LoupixDeck](https://github.com/RadiatorTwo/LoupixDeck) with live entity states, dynamic controls and rotary support.

<p align="center">
  <img src="docs/images/deck-overview.png" alt="Home Assistant controls on LoupixDeck" width="900">
</p>

## Features

- Browse Home Assistant entities by area directly in the LoupixDeck command picker.
- Show live entity states, values and units on touch buttons.
- Use Home Assistant and MDI icons with automatic state-aware coloring.
- Open live control folders for devices with multiple actions.
- Control common entities such as lights, switches, covers, climate devices, fans, media players and locks.
- Display sensor values without creating custom commands.
- Control dimmable light brightness from a rotary encoder.
- Customize each button label, icon, visibility, text size, layout and icon color.
- Use a generic Call Service command for advanced Home Assistant actions.

<p align="center">
  <img src="docs/images/entity-picker.png" alt="Home Assistant entities in the LoupixDeck command picker" width="760">
</p>

## Requirements

- LoupixDeck 1.72.0 or later.
- A Home Assistant instance reachable from the computer running LoupixDeck.
- A Home Assistant Long-Lived Access Token.

## Installation

Download the current `homeassistant-<version>-any.zip` package from the [GitHub Releases page](https://github.com/Vencite/LoupixDeck.Plugin.HomeAssistant/releases).

In LoupixDeck, open the Plugins window, go to the installed plugins page and install the downloaded ZIP. Restart LoupixDeck if requested.

The release package is built by the official LoupixDeck Plugin SDK release workflow.

## Connect to Home Assistant

1. In Home Assistant, open your profile.
2. Open `Security`.
3. Create a `Long-Lived Access Token`.
4. Open the Home Assistant plugin settings in LoupixDeck.
5. Enter the Home Assistant URL and token, then save.
6. Use `Test Connection` to verify the configuration.

The token is stored in the LoupixDeck plugin settings. It should never be placed in button command parameters.

## Add controls

Open the LoupixDeck command picker and choose:

`Home Assistant > Area > Entity type > Entity > Action`

The available actions are generated from the entities and capabilities reported by Home Assistant.

For entities with multiple useful actions, choose `Controls folder` to open a live control page on the deck. Lights that report adjustable white and Kelvin limits offer warm, midpoint and cool presets within their range.

On an existing **Controls folder** button, use **Position** to resize the icon or move the icon, label and state independently. The **LabelSize** setting on a controls folder also scales the captions inside it, including subfolders. Long captions shrink to fit.

A `Connection status` command is also available. It shows the current Home Assistant connection state and the time of the last entity update. Use **Status size** and **Time size** to adjust the two lines independently.

## Custom touch button

Choose **Home Assistant > Custom button** and select an entity from the list. The button displays its state by default. Enable **Toggle on press** for lights, switches, fans, groups, automations, humidifiers, input booleans or sirens.

Use the sliders to adjust label and state sizes. **Icon size** scales the icon from 50% to 100% of the space available without moving the text. Existing buttons default to 100%. You can set different MDI icons and colors for active and inactive states. Choose **Home Assistant** to follow the entity icon, select a symbol from the list, or choose **Custom MDI** to enter a name. Leave colors blank for automatic styling. Each button switches independently between On, Off and Unavailable.

To use the LoupixDeck symbol picker, turn off **Show icon** and add a Symbol layer in the button editor. An indicator layer can show brightness for dimmable lights or the target temperature for thermostats that report a single setpoint and range.

Enable **Advanced** in Custom button, Controls folder or Connection status to shift each element by up to 90 pixels per axis. Positive X moves right and positive Y moves down. Large offsets can move content off the key. Disable Advanced to restore the automatic layout.

## Button customization

Entity buttons can use the automatic Home Assistant presentation or override it per binding.

<p align="center">
  <img src="docs/images/button-customization.png" alt="Home Assistant button customization in LoupixDeck" width="760">
</p>

| Option | Purpose |
| --- | --- |
| `ShowIcon` | Show or hide the entity icon |
| `Label` | Use a custom label, or `auto` for the Home Assistant friendly name |
| `Icon` | Use a custom MDI icon, or `auto` for the resolved entity icon |
| `StateSize` | Change the state text size |
| `LabelSize` | Change the label text size |
| `ShowLabel` | Show or hide the label |
| `ShowState` | Show or hide the current state |
| `Layout` | Choose the icon and text arrangement |
| `IconColor` | Override the icon color with `#RRGGBB` |

Existing buttons with a blank or `auto` icon follow Home Assistant registry, state and frontend icons after synchronization. Explicit button icons take priority. Dashboard card overrides are local to the dashboard.

MDI icon names can be entered with the `mdi:` prefix, for example `mdi:television`.

## Supported controls

The exact actions shown depend on the capabilities reported by Home Assistant.

| Entity type | Examples |
| --- | --- |
| Light | On, off, toggle, brightness |
| Switch and input boolean | On, off, toggle |
| Climate | Temperature controls, HVAC mode, vertical swing and horizontal swing when supported |
| Cover | Open, close, stop and position controls when supported |
| Fan | Power and percentage controls when supported |
| Media player | Playback and volume controls when supported |
| Lock | Lock and unlock |
| Sensor | Live read-only state with unit |
| Scene | Activate |
| Script | Run |
| Button | Press |

### Rotary controls

Dimmable lights expose a brightness dial preset.

- Rotate to change brightness in 5 percent steps.
- Press to toggle the light.
- The dial indicator uses the cached Home Assistant brightness value.

## Advanced: Call Service

<details>
<summary>Generic Home Assistant service calls</summary>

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

## Current limitations

- Rotary presets currently focus on light brightness.
- Existing buttons keep their saved layers. Hide or remove any old Text or Symbol layer that covers the plugin image.
- Icons use the offline LoupixDeck catalog. An unknown icon name may show a dashed placeholder. Clear the override to restore the automatic icon.
- Avoid commas, parentheses and semicolons in custom labels because they are part of the host command syntax.
- The generic `Call Service` command does not provide the same live entity rendering as entity actions selected from the dynamic menu.

## Development

Build instructions and the release process are in [DEVELOPMENT.md](DEVELOPMENT.md).

## License

Plugin code is available under the MIT License. See [LICENSE](LICENSE).

The Home Assistant logo has separate attribution and licensing information in [LICENSES/home-assistant-logo.md](LICENSES/home-assistant-logo.md).

Developed with AI assistance.
