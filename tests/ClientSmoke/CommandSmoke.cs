using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text.Json;
using LoupixDeck.Plugin.HomeAssistant;
using LoupixDeck.Plugin.HomeAssistant.Commands;
using LoupixDeck.Plugin.HomeAssistant.Rendering;
using LoupixDeck.PluginSdk;

/// <summary>
/// Checks the command layer against a synthetic Home Assistant server: dynamic entity submenus, the
/// per-entity service commands, the generic service escape hatch and the touch-button rendering.
/// </summary>
internal static class CommandSmoke
{
    public static async Task RunAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        int port = FreePort();
        using var listener = new HttpListener();
        listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        listener.Start();
        var server = new ControlServer(listener, timeout.Token);
        _ = server.RunAsync();

        var host = new RecordingHost();
        host.Settings.Set("url", $"http://127.0.0.1:{port}");
        host.Settings.Set("accessToken", "token");

        var plugin = new HomeAssistantPlugin();
        plugin.Initialize(host);

        IMenuContributor menu = plugin;
        await UntilAsync(async () =>
        {
            IReadOnlyList<MenuNode> nodes = await menu.GetMenuNodes(ButtonTargets.TouchButton);
            return nodes.Any(node => node.Children.Any(area => area.Children.Any(child => child.Name == "Lights")));
        }, timeout.Token);

        // The dynamic menu mirrors the controllable domains of the cache, with the entity id baked
        // into the shared parameter of a stable command.
        IReadOnlyList<MenuNode> roots = await menu.GetMenuNodes(ButtonTargets.TouchButton);
        Check(server.RegistryRequests == 3, "opening the picker uses cached registry metadata only");
        MenuNode group = roots.Single(node => node.Name == "Home Assistant");
        Check(group.Children.All(child => child.Name != "Not connected"), "connected menu");
        Check(group.Children.Any(child => child.Name == "Office") && group.Children.Any(child => child.Name == "Garden"),
            "entities are grouped by Home Assistant area");
        IReadOnlyList<MenuNode> domains = group.Children.SelectMany(area => area.Children).ToArray();
        MenuNode sensor = domains.Single(child => child.Name == "Sensors").Children.Single();
        Check(sensor.Children.Single().CommandName == "HomeAssistant.ShowEntity", "sensor offers a display-only action");

        MenuNode office = group.Children.Single(child => child.Name == "Office").Children
            .Single(child => child.Name == "Lights").Children.Single(child => child.Name == "Office Light");
        Check(group.Children.Single(child => child.Name == "Office").Children
            .Single(child => child.Name == "Switches").Children.Single().Name == "Kettle",
            "device area is used when the entity has no direct area");
        Check(!domains.SelectMany(domain => domain.Children).Any(entity => entity.Name == "Hidden"),
            "hidden registry entities are excluded from the picker");
        Check(office.Children.Count == 4, "light offers a controls folder and three actions");
        Check(office.Children.Any(child => child.Name == "Office Light · Toggle" && child.CommandName == "HomeAssistant.ToggleEntity"),
            "light toggle leaf");
        Check(office.Children.All(child => child.Name.Contains("Office Light", StringComparison.OrdinalIgnoreCase)),
            "searchable action names include the entity name");
        Check(office.Children.All(child => child.Parameters["EntityId"] == "light.office"), "leaf bakes the entity id");

        MenuNode movie = domains.Single(child => child.Name == "Scenes").Children.Single(child => child.Name == "Movie Night");
        Check(movie.Children.Any(child => child.CommandName == "HomeAssistant.ActivateScene"), "scene has its own action");
        Check(domains.Single(child => child.Name == "Buttons").Children.Single().Children.Any(child => child.CommandName == "HomeAssistant.PressButton"),
            "button has its own action");

        // Execution forwards the entity id to the matching service call.
        List<IPluginCommand> commands = plugin.GetCommands().ToList();
        Check(commands.Count == 15, "fifteen commands registered");
        IPluginCommand toggle = commands.Single(command => command.Descriptor.CommandName == "HomeAssistant.ToggleEntity");
        IPluginCommand call = commands.Single(command => command.Descriptor.CommandName == "HomeAssistant.CallService");
        IPluginCommand show = commands.Single(command => command.Descriptor.CommandName == "HomeAssistant.ShowEntity");
        Check(((IDisplayImageCommand)show).UpdateInterval == TimeSpan.FromSeconds(5), "state display has a five-second polling fallback");
        int callsBeforeShow = server.Calls.Count;
        await show.Execute(Context(host, "sensor.temp"));
        Check(server.Calls.Count == callsBeforeShow, "sensor display never calls a service");

        await toggle.Execute(Context(host, "light.office"));
        await server.WaitForCallsAsync(1, timeout.Token);
        Check(server.Calls[0] == new ServiceCall("homeassistant", "toggle", "light.office"), "toggle call");

        await call.Execute(Context(host, "script", "turn_on", "script.goodnight"));
        await server.WaitForCallsAsync(2, timeout.Token);
        Check(server.Calls[1] == new ServiceCall("script", "turn_on", "script.goodnight"), "generic service call");

        int before = server.Calls.Count;
        await toggle.Execute(Context(host, "Not An Id"));
        Check(server.Calls.Count == before, "invalid entity is not sent");
        Check(host.Recorder.Warnings.Any(warning => warning.Contains("entity_id")), "invalid entity is reported");

        // Trailing display parameters do not change execution: only the entity id is forwarded.
        await toggle.Execute(Context(host, "light.office", "False", "Custom", "mdi:lightbulb"));
        await server.WaitForCallsAsync(before + 1, timeout.Token);
        Check(server.Calls[before] == new ServiceCall("homeassistant", "toggle", "light.office"), "override parameters are execution-neutral");

        await call.Execute(Context(host, "light", "turn on"));
        Check(server.Calls.Count == before + 1, "invalid service is not sent");

        string data = Uri.EscapeDataString("{\"brightness_pct\":50,\"transition\":2}");
        string targets = Uri.EscapeDataString("{\"entity_id\":[\"light.office\",\"light.desk\"],\"area_id\":\"office\"}");
        await call.Execute(Context(host, "light", "turn_on", "none", data, targets));
        Check(server.LastRequest.GetProperty("service_data").GetProperty("transition").GetInt32() == 2 &&
            server.LastRequest.GetProperty("target").GetProperty("entity_id").GetArrayLength() == 2,
            "escaped JSON preserves service data and multiple targets on the wire");
        int advancedCount = server.Calls.Count;
        await call.Execute(Context(host, "light", "turn_on", "none", "%7Binvalid", targets));
        await call.Execute(Context(host, "light", "turn_on", "none", data, Uri.EscapeDataString("{\"entity_id\":7}")));
        Check(server.Calls.Count == advancedCount, "malformed data and targets never reach HA");
        var dial = (IAdjustmentCommand)commands.Single(command => command.Descriptor.CommandName == "HomeAssistant.AdjustBrightness");
        Check(plugin.GetDialPresets().Single().Id == "brightness:light.desk", "only dimmable lights have rotary presets");
        Check(dial.GetValue(Context(host, "light.desk"))?.Normalized > 0.49, "dial reads cached brightness");
        await dial.ApplyAdjustment(Context(host, "light.desk"), 2);
        Check(server.LastRequest.GetProperty("service_data").GetProperty("brightness_step_pct").GetInt32() == 10,
            "dial sends a relative brightness adjustment");
        await dial.ApplyReset(Context(host, "light.desk"));
        Check(server.Calls.Last().Service == "toggle", "dial press toggles the light");
        MenuNode dimmer = domains.Where(child => child.Name == "Lights").SelectMany(child => child.Children).Single(child => child.Name == "Desk");
        Check(dimmer.Children.Count == 11, "dimmable light offers a folder and brightness presets");
        var serviceCommand = commands.Single(command => command.Descriptor.CommandName == "HomeAssistant.EntityService");
        MenuNode brightnessLeaf = dimmer.Children.First(child => child.CommandName == serviceCommand.Descriptor.CommandName);
        Check(brightnessLeaf.Parameters["EntityId"] == "light.desk" &&
              brightnessLeaf.Parameters["Service"] == "turn_on" &&
              brightnessLeaf.Parameters.Count == 3,
            "new menu actions carry entity, service and data as separate named values");
        string[] serviceParameters = HostParameters(serviceCommand, brightnessLeaf);
        await serviceCommand.Execute(Context(host, serviceParameters));
        Check(server.LastRequest.GetProperty("service_data").GetProperty("brightness_pct").GetInt32() == 25,
            "entity menu action retains its service payload after display parameters");
        var legacyParameters = serviceCommand.Descriptor.Parameters.Select(parameter => parameter.DefaultValue ?? "").ToArray();
        legacyParameters[0] = "light.desk|turn_on|" + brightnessLeaf.Parameters["ServiceData"];
        await serviceCommand.Execute(Context(host, legacyParameters));
        Check(server.Calls.Last() == new ServiceCall("light", "turn_on", "light.desk") &&
              server.LastRequest.GetProperty("service_data").GetProperty("brightness_pct").GetInt32() == 25,
            "saved packed bindings retain their entity, service and payload");
        legacyParameters[6] = "turn_off";
        legacyParameters[7] = "none";
        await serviceCommand.Execute(Context(host, legacyParameters));
        Check(server.Calls.Last() == new ServiceCall("light", "turn_off", "light.desk") &&
              !server.LastRequest.TryGetProperty("service_data", out _),
            "explicit service and payload override the legacy packed action");
        serviceParameters[2] = "Desk";
        var serviceCanvas = new RecordingCanvas();
        ((IDisplayImageCommand)serviceCommand).RenderImage(Context(host, serviceParameters), serviceCanvas);
        Check(serviceCanvas.Texts[1].Text == "Desk", "capability actions retain customizable live labels");

        // The host's real assignment rule must work for every dynamic action, not just light.
        MenuNode[] allLeaves = domains.SelectMany(domain => domain.Children).SelectMany(entity => entity.Children).ToArray();
        foreach (MenuNode leaf in allLeaves)
        {
            IPluginCommand assignedCommand = commands.Single(command => command.Descriptor.CommandName == leaf.CommandName);
            string[] assigned = HostParameters(assignedCommand, leaf);
            Check(assigned.Length > 0 && assigned[0] == leaf.Parameters["EntityId"],
                $"host can assign {leaf.Name}");
        }
        Check(allLeaves.Any(leaf => leaf.Name.Contains("Temperature +")) &&
              allLeaves.Any(leaf => leaf.Name.Contains("Temperature −")) &&
              allLeaves.Any(leaf => leaf.Name.Contains("· heat")), "climate exposes separate controls");
        foreach (string domain in new[] { "light", "cover", "climate", "fan", "media_player", "lock", "input_number", "switch" })
            Check(allLeaves.Any(leaf => leaf.CommandName == "HomeAssistant.OpenEntityControls" &&
                leaf.Parameters["EntityId"].StartsWith(domain + '.', StringComparison.Ordinal)),
                $"{domain} has a dynamic controls folder");
        MenuNode climate = domains.Single(domain => domain.Name == "Climate").Children.Single();
        var openControls = commands.Single(command => command.Descriptor.CommandName == "HomeAssistant.OpenEntityControls");
        var folderArgs = HostParameters(openControls, dimmer.Children.First());
        folderArgs[3] = "mdi:thermometer";
        var legacyFolder = new RecordingCanvas();
        ((IDisplayImageCommand)openControls).RenderImage(Context(host, folderArgs[..^1]), legacyFolder);
        Check(legacyFolder.SymbolSize * 2 == legacyFolder.IndicatorBottom - legacyFolder.IndicatorTop,
            "a narrow thermometer retains its proportions on legacy folder buttons");
        folderArgs[^1] = """{"positioning":true,"iconY":3,"labelY":-4,"stateY":-2,"iconSize":50}""";
        var adjustedFolder = new RecordingCanvas();
        ((IDisplayImageCommand)openControls).RenderImage(Context(host, folderArgs), adjustedFolder);
        Check(adjustedFolder.IndicatorBottom - adjustedFolder.IndicatorTop == legacyFolder.SymbolSize &&
            adjustedFolder.IndicatorTop + adjustedFolder.IndicatorBottom == legacyFolder.IndicatorTop + legacyFolder.IndicatorBottom + 6 &&
            adjustedFolder.Texts[0].Top == legacyFolder.Texts[0].Top - 2 &&
            adjustedFolder.Texts[1].Top == legacyFolder.Texts[1].Top - 4, "folder button supports independent positioning");
        await openControls.Execute(Context(host, folderArgs));
        var kelvin = host.OpenedFolder!.BuildEntries().Where(e => e.Text.EndsWith(" K")).ToArray();
        Check(kelvin.Select(e => e.Text).SequenceEqual(["2200 K", "4350 K", "6500 K"]), "lamp-specific white presets");
        await kelvin[1].OnPress!();
        Check(server.LastRequest.GetProperty("service_data").GetProperty("color_temp_kelvin").GetInt32() == 4350,
            "folder sets white temperature in kelvin");
        await openControls.Execute(Context(host, HostParameters(openControls, climate.Children.First())));
        Check(host.OpenedFolder is not null, "controls command opens a native SDK folder");
        IFolderProvider folder = host.OpenedFolder!;
        folder.OnEnter();
        var folderEntries = folder.BuildEntries();
        Check(folderEntries.Any(entry => entry.Text == "HVAC mode" && entry.OpensFolder is not null) &&
              folderEntries.Any(entry => entry.Text == "Swing ↕" && entry.OpensFolder is not null) &&
              folderEntries.Any(entry => entry.Text == "Swing ↔" && entry.OpensFolder is not null) &&
              folderEntries.Any(entry => entry.Text == "Temp +") &&
              folderEntries.Any(entry => entry.Text == "Temp −"), "climate folder exposes live modes, swing and temperature steps");
        foreach (FolderEntry entry in folderEntries)
        {
            var tile = new RecordingCanvas();
            entry.Render!(tile);
            Check(entry.TextColor.A == 0 && tile.SymbolSize == Math.Min(tile.Width, tile.Height) / 2 &&
                tile.IndicatorBottom < tile.Texts.Single().Top && tile.Texts.Single().Text == entry.Text,
                "folder captions are below uniform symbols");
        }
        var smallFolder = new EntityControlsFolder(host, new HomeAssistantCommandAccess(() => null, _ => null),
            () => commands, "light.desk", 8);
        var smallTile = new RecordingCanvas();
        smallFolder.BuildEntries().Single().Render!(smallTile);
        Check(smallTile.Texts.Single().FontSize < smallTile.Width * 0.16f, "folder respects smaller label size");
        FolderEntry up = folderEntries.Single(entry => entry.Text == "Temp +");
        await up.OnPress!();
        Check(server.LastRequest.GetProperty("service_data").GetProperty("temperature").GetDouble() == 21.5,
            "folder increases the cached climate target by its supported step");
        FolderEntry modesEntry = folderEntries.Single(entry => entry.Text == "HVAC mode");
        var modeFolder = modesEntry.OpensFolder!;
        FolderEntry[] modeEntries = modeFolder.BuildEntries().ToArray();
        Check(modeEntries.Any(entry => entry.Text == "heat") &&
            modeEntries.All(entry => entry.Text != "off" && entry.Render is not null),
            "HVAC modes have icons and do not duplicate the dedicated Off action");
        Check(folderEntries.Count(entry => entry.Text == "Off") == 1, "climate has one Off action");
        FolderEntry[] verticalSwing = folderEntries.Single(entry => entry.Text == "Swing ↕").OpensFolder!.BuildEntries().ToArray();
        FolderEntry[] horizontalSwing = folderEntries.Single(entry => entry.Text == "Swing ↔").OpensFolder!.BuildEntries().ToArray();
        Check(verticalSwing.Any(entry => entry.Text == "vertical") &&
            horizontalSwing.Any(entry => entry.Text == "horizontal"), "swing folders show available modes");
        await verticalSwing.Single(entry => entry.Text == "vertical").OnPress!();
        Check(server.LastRequest.GetProperty("service").GetString() == "set_swing_mode" &&
            server.LastRequest.GetProperty("service_data").GetProperty("swing_mode").GetString() == "vertical",
            "vertical swing sends its selected mode");
        await horizontalSwing.Single(entry => entry.Text == "horizontal").OnPress!();
        Check(server.LastRequest.GetProperty("service").GetString() == "set_swing_horizontal_mode" &&
            server.LastRequest.GetProperty("service_data").GetProperty("swing_horizontal_mode").GetString() == "horizontal",
            "horizontal swing sends its selected mode");
        folder.OnExit();
        MenuNode media = domains.Single(domain => domain.Name == "Media players").Children.Single();
        await openControls.Execute(Context(host, HostParameters(openControls, media.Children.First())));
        FolderEntry[] mediaEntries = host.OpenedFolder!.BuildEntries().ToArray();
        Check(mediaEntries[0].Text == "State off" && mediaEntries.Count(entry => entry.Text == "Off") == 1,
            "media status is distinct from its single Off action");
        FolderEntry[] mediaActions = mediaEntries.Where(entry => entry.Text is "Play" or "Pause" or "Stop" or "Prev" or "Next").ToArray();
        Check(mediaActions.Length > 0 && mediaActions.All(entry => entry.Render is not null),
            "media controls have action icons");
        IFolderProvider? previousFolder = host.OpenedFolder;
        var brokenFolder = new OpenEntityControlsCommand(
            new HomeAssistantCommandAccess(() => null, _ => throw new InvalidOperationException()), () => commands);
        await brokenFolder.Execute(Context(host, "climate.hall"));
        Check(ReferenceEquals(host.OpenedFolder, previousFolder) &&
            host.Recorder.Warnings.Any(warning => warning.Contains("unable to build controls")),
            "invalid folder data is logged before it reaches the host");
        // Dispatch every menu action through the same parameters a real host persists.
        foreach (MenuNode leaf in allLeaves)
        {
            IPluginCommand action = commands.Single(command => command.Descriptor.CommandName == leaf.CommandName);
            int beforeAction = server.Calls.Count;
            await action.Execute(Context(host, HostParameters(action, leaf)));
            if (leaf.CommandName is "HomeAssistant.ShowEntity" or "HomeAssistant.OpenEntityControls")
            {
                Check(server.Calls.Count == beforeAction, $"{leaf.Name} does not call a service");
                if (leaf.CommandName == "HomeAssistant.OpenEntityControls")
                    Check(host.OpenedFolder?.BuildEntries().Count > 0, $"{leaf.Name} opens a populated folder");
                continue;
            }
            await server.WaitForCallsAsync(beforeAction + 1, timeout.Token);
            string expectedDomain;
            string expectedService;
            if (leaf.CommandName == "HomeAssistant.EntityService")
            {
                expectedDomain = leaf.Parameters["EntityId"].Split('.')[0];
                expectedService = leaf.Parameters["Service"];
            }
            else if (leaf.CommandName is "HomeAssistant.IncreaseTemperature" or "HomeAssistant.DecreaseTemperature")
            {
                expectedDomain = "climate";
                expectedService = "set_temperature";
            }
            else
            {
                expectedDomain = leaf.CommandName switch
                {
                    "HomeAssistant.ActivateScene" => "scene",
                    "HomeAssistant.RunScript" => "script",
                    "HomeAssistant.PressButton" => "button",
                    _ => "homeassistant"
                };
                expectedService = leaf.CommandName switch
                {
                    "HomeAssistant.TurnOnEntity" or "HomeAssistant.ActivateScene" or "HomeAssistant.RunScript" => "turn_on",
                    "HomeAssistant.TurnOffEntity" => "turn_off",
                    "HomeAssistant.PressButton" => "press",
                    _ => "toggle"
                };
            }
            Check(server.Calls[beforeAction].Domain == expectedDomain &&
                  server.Calls[beforeAction].Service == expectedService,
                $"{leaf.Name} calls the correct HA action");
        }



        var connection = (IDisplayImageCommand)commands.Single(command =>
            command.Descriptor.CommandName == "HomeAssistant.ConnectionStatus");
        var connectionCanvas = new RecordingCanvas();
        Check(connection.RenderImage(Context(host), connectionCanvas) &&
            connectionCanvas.Texts.Any(text => text.Text == "Connected") &&
            connectionCanvas.Texts.Any(text => text.Text.Contains(':')),
            "connection tile shows live status and last entity update time");
        var smaller = new RecordingCanvas();
        connection.RenderImage(Context(host, """{"statusSize":8,"timeSize":9}"""), smaller);
        Check(smaller.Texts[0].FontSize == 8 && smaller.Texts[1].FontSize == 9, "status and time scale independently");
        Check(connectionCanvas.IndicatorTop >= connectionCanvas.Height / 5 &&
            connectionCanvas.Texts.Single(text => text.Text == "Connected").Top >= connectionCanvas.Height / 2 &&
            connectionCanvas.Texts.Single(text => text.Text.Contains(':')).Top >= connectionCanvas.Height * 3 / 4,
            "connection tile places its icon centrally and its timestamp near the bottom");
        Check(plugin.Metadata.Icon is { Length: > 8 } logo && logo[0] == 0x89 && logo[1] == (byte)'P',
            "plugin metadata contains the Home Assistant logo");
        Check(commands.OfType<IDisplayImageCommand>().All(c => c.Descriptor.ButtonLayout?.Mode == ButtonLayoutMode.None), "no extra host layers");
        var custom = commands.OfType<CustomButtonCommand>().Single();
        var form = await custom.GetForm(new ParameterFormRequest
        {
            Parameters = ["{}"], ParameterName = "Options", Values = new Dictionary<string, string>()
        });
        Check(form!.Fields.Single(f => f.Name == "entity").Choices.Any(c => c.Value == "light.desk"),
            "form offers cached entities");
        Check(form.Fields.Single(f => f.Name == "onPick").Choices.Any(c => c.Value == "mdi:desk-lamp"),
            "icon selector offers HA icons");
        var chosen = new RecordingCanvas();
        custom.RenderImage(Context(host, """{"entity":"light.office","onPick":"mdi:home"}"""), chosen);
        Check(chosen.Symbols.Contains("home"), "picker overrides automatic icon");
        var desk = Context(host, """{"entity":"light.desk","onIcon":"mdi:ceiling-light","onColor":"#112233"}""");
        var kettle = Context(host, """{"entity":"switch.kettle"}""");
        Check(custom.GetButtonState(desk) == "On" && custom.GetButtonState(kettle) == "Off" &&
            custom.GetButtonState(Context(host, "invalid")) == "Unavailable", "button states are independent");
        Check(custom.GetValue(desk)?.Normalized is > 0.50 and < 0.51 &&
            custom.GetValue(Context(host, """{"entity":"climate.hall"}"""))?.Text == "21°" &&
            custom.GetValue(kettle) is null, "indicator values use cached brightness and temperature");
        var customCanvas = new RecordingCanvas();
        Check(custom.RenderImage(desk, customCanvas) && customCanvas.Symbols.Contains("ceiling-light") &&
            customCanvas.SymbolColor == new PluginColor(17, 34, 51), "active appearance uses form values");
        Check(form.Fields.Single(f => f.Name == "iconSize") is
            { Kind: FormFieldKind.Slider, Minimum: 50, Maximum: 100, Value: "100" }, "icon size slider defaults to full size");
        foreach (int percent in new[] { 50, 75, 100, 101 })
        {
            var scaled = new RecordingCanvas();
            custom.RenderImage(Context(host, JsonSerializer.Serialize(new { entity = "light.desk",
                onIcon = "mdi:ceiling-light", iconSize = percent })), scaled);
            int expected = percent > 100 ? customCanvas.SymbolSize : (customCanvas.SymbolSize * percent + 50) / 100;
            Check(scaled.SymbolSize == expected && scaled.Texts.SequenceEqual(customCanvas.Texts) &&
                scaled.IndicatorTop + expected / 2 == customCanvas.IndicatorTop + customCanvas.SymbolSize / 2,
                "icon scaling preserves text and symbol center");
        }
        var withoutLabel = new RecordingCanvas();
        custom.RenderImage(Context(host, """{"entity":"light.desk","showLabel":false,"onIcon":"mdi:flash"}"""), withoutLabel);
        Check(withoutLabel.IndicatorBottom < withoutLabel.Texts.Single().Top &&
            withoutLabel.SymbolSize * 2 == withoutLabel.IndicatorBottom - withoutLabel.IndicatorTop,
            "a narrow flash stays above the state when the label is hidden");
        var moved = new RecordingCanvas();
        custom.RenderImage(Context(host, """{"entity":"light.desk","onIcon":"mdi:ceiling-light","positioning":true,"iconX":-4,"iconY":3,"labelX":7,"labelY":-2,"stateX":5,"stateY":1}"""), moved);
        Check(moved.SymbolLeft == customCanvas.SymbolLeft - 4 && moved.IndicatorTop == customCanvas.IndicatorTop + 3 &&
            moved.Texts[0].Left == customCanvas.Texts[0].Left + 5 && moved.Texts[0].Top == customCanvas.Texts[0].Top + 1 &&
            moved.Texts[1].Left == customCanvas.Texts[1].Left + 7 && moved.Texts[1].Top == customCanvas.Texts[1].Top - 2,
            "custom icon, state and label move independently");
        Check(ButtonOffset.Read(new Dictionary<string, string> { ["iconX"] = "75" }, "icon") == default,
            "disabled positioning ignores retained offsets");
        int beforeCustom = server.Calls.Count;
        await custom.Execute(desk);
        Check(server.Calls.Count == beforeCustom, "custom button is display only by default");
        await custom.Execute(Context(host, """{"entity":"light.desk","toggle":true}"""));
        Check(server.Calls.Last() == new ServiceCall("homeassistant", "toggle", "light.desk"), "custom toggle targets selected entity");
        var refreshClock = System.Diagnostics.Stopwatch.StartNew();
        await connection.Execute(Context(host));
        Check(server.StateRequests == 2 && refreshClock.ElapsedMilliseconds >= 400,
            "status refresh waits for host touch feedback before fetching states");

        // Rendering reads the cached state and stays synchronous.
        var activeCanvas = new RecordingCanvas();
        bool rendered = ((IDisplayImageCommand)toggle).RenderImage(Context(host, "light.office"), activeCanvas);
        Check(rendered && activeCanvas.TextDraws == 2 && activeCanvas.Symbols.Contains("floor-lamp"), "legacy button follows HA platform icons");

        var inactiveCanvas = new RecordingCanvas();
        ((IDisplayImageCommand)toggle).RenderImage(Context(host, "switch.kettle"), inactiveCanvas);
        Check(inactiveCanvas.Symbols.Contains("star"), "registry icon overrides the switch domain icon");
        var unavailableCanvas = new RecordingCanvas();
        ((IDisplayImageCommand)toggle).RenderImage(Context(host, "switch.unavailable"), unavailableCanvas);
        var unknownStateCanvas = new RecordingCanvas();
        ((IDisplayImageCommand)toggle).RenderImage(Context(host, "switch.unknown"), unknownStateCanvas);
        Check(unavailableCanvas.Texts[0].Color != inactiveCanvas.Texts[0].Color &&
              unknownStateCanvas.Texts[0].Color != inactiveCanvas.Texts[0].Color &&
              unknownStateCanvas.Texts[0].Color != unavailableCanvas.Texts[0].Color,
            "unavailable, unknown and off have distinct visual treatments");
        CheckLayout(unavailableCanvas, "unavailable entity layout");
        var narrowUnavailable = new RecordingCanvas { Width = 60, Height = 180 };
        ((IDisplayImageCommand)toggle).RenderImage(Context(host, "switch.unavailable"), narrowUnavailable);
        Check(narrowUnavailable.Texts.Any(text => text.Text == "N/A"),
            "narrow buttons abbreviate unavailable without wrapping");
        CheckLayout(unknownStateCanvas, "unknown entity layout");

        var sensorCanvas = new RecordingCanvas();
        ((IDisplayImageCommand)show).RenderImage(Context(host, "sensor.temp"), sensorCanvas);
        Check(sensorCanvas.Symbols.Contains("eye"), "sensor domain icon is resolved");
        Check(sensorCanvas.Texts[0].Text == "21 °C", "sensor state includes its unit");

        var unknownCanvas = new RecordingCanvas();
        Check(((IDisplayImageCommand)toggle).RenderImage(Context(host, "light.ghost"), unknownCanvas) &&
              unknownCanvas.Texts[0].Text == "No state", "unknown entity renders a placeholder");

        var emptyCanvas = new RecordingCanvas();
        Check(!((IDisplayImageCommand)toggle).RenderImage(Context(host), emptyCanvas), "missing parameter does not render");

        // Per-button display overrides live in the trailing parameters; legacy one-parameter
        // bindings render identically to before.
        var labelCanvas = new RecordingCanvas();
        ((IDisplayImageCommand)toggle).RenderImage(Context(host, "light.office", "True", "Biuro"), labelCanvas);
        Check(labelCanvas.Texts[1].Text.StartsWith("Biuro", StringComparison.Ordinal), "custom label wins over friendly name");
        Check(labelCanvas.SymbolSize > activeCanvas.SymbolSize, "short label gives the icon more room");

        var sizedCanvas = new RecordingCanvas();
        ((IDisplayImageCommand)toggle).RenderImage(Context(host, "light.office", "True", "Biuro",
            "auto", "16", "18"), sizedCanvas);
        Check(sizedCanvas.Texts[0].FontSize == 16 && sizedCanvas.Texts[1].FontSize == 18,
            "per-button state and label sizes are applied");
        CheckLayout(sizedCanvas, "custom text sizes keep the layout disjoint");
        var sizedLongCanvas = new RecordingCanvas();
        ((IDisplayImageCommand)toggle).RenderImage(Context(host, "light.long_name", "True", "auto",
            "auto", "18", "18"), sizedLongCanvas);
        CheckLayout(sizedLongCanvas, "large text on a two-line label keeps the layout disjoint", requireIndicator: false);
        Check(sizedLongCanvas.Texts[1].Height >= 44, "two large label lines fit without clipping");
        var smallCanvas = new RecordingCanvas { Width = 80, Height = 80 };
        ((IDisplayImageCommand)toggle).RenderImage(Context(host, "light.long_name", "True", "auto", "auto", "18", "18"), smallCanvas);
        Check(smallCanvas.Texts[1].Height >= 44, "small key prioritizes two readable label lines over the icon");

        var iconCanvas = new RecordingCanvas();
        ((IDisplayImageCommand)toggle).RenderImage(Context(host, "light.office", "True", "", "mdi:lightbulb"), iconCanvas);
        Check(iconCanvas.Symbols.Contains("lightbulb"), "custom mdi icon is drawn");
        Check(iconCanvas.FilledCircles == 0 && iconCanvas.OutlinedCircles == 0, "icon replaces the circle indicator");

        var iconOnlyCanvas = new RecordingCanvas();
        ((IDisplayImageCommand)toggle).RenderImage(Context(host, "light.office", "True", "auto",
            "mdi:lightbulb", "11", "13"), iconOnlyCanvas);
        Check(iconOnlyCanvas.Symbols.Contains("lightbulb") && iconOnlyCanvas.Texts[1].Text != "mdi:lightbulb",
            "icon-only override survives host removal of blank label parameter");
        var compactIconCanvas = new RecordingCanvas();
        ((IDisplayImageCommand)toggle).RenderImage(Context(host, "light.office", "True", "mdi:lightbulb"), compactIconCanvas);
        Check(compactIconCanvas.Symbols.Contains("lightbulb"), "legacy icon-only override survives a missing label");

        var entityIconCanvas = new RecordingCanvas();
        ((IDisplayImageCommand)toggle).RenderImage(Context(host, "light.desk"), entityIconCanvas);
        Check(entityIconCanvas.Symbols.Contains("desk-lamp"),
            "HA icon uses the full offline MDI catalog");
        var customEntityIconCanvas = new RecordingCanvas();
        ((IDisplayImageCommand)toggle).RenderImage(Context(host, "light.custom"), customEntityIconCanvas);
        Check(customEntityIconCanvas.Symbols.Contains("flash"), "supported HA icon attribute is used");

        var hiddenCanvas = new RecordingCanvas();
        ((IDisplayImageCommand)toggle).RenderImage(Context(host, "light.office", "False"), hiddenCanvas);
        Check(hiddenCanvas.Symbols.Count == 0 && hiddenCanvas.FilledCircles == 0 && hiddenCanvas.OutlinedCircles == 0,
            "hidden icon removes the indicator zone");
        Check(hiddenCanvas.Texts[0].Top < activeCanvas.Texts[0].Top, "hidden icon moves text up");

        string[] layoutArgs = toggle.Descriptor.Parameters.Select(parameter => parameter.DefaultValue ?? "").ToArray();
        layoutArgs[0] = "light.office";
        layoutArgs[1] = "False";
        var centeredText = new RecordingCanvas();
        ((IDisplayImageCommand)toggle).RenderImage(Context(host, layoutArgs), centeredText);
        Check(centeredText.Texts.Count == 2 && centeredText.Texts[0].Top > 10,
            "text is vertically centered when the icon is hidden");
        layoutArgs[^2] = "TextBottom";
        var bottomText = new RecordingCanvas();
        ((IDisplayImageCommand)toggle).RenderImage(Context(host, layoutArgs), bottomText);
        Check(bottomText.Texts[0].Top > centeredText.Texts[0].Top, "layout moves text to the bottom");
        string[] topArgs = toggle.Descriptor.Parameters.Select(parameter => parameter.DefaultValue ?? "").ToArray();
        topArgs[0] = "light.office";
        topArgs[^2] = "TextTop";
        var topText = new RecordingCanvas();
        ((IDisplayImageCommand)toggle).RenderImage(Context(host, topArgs), topText);
        Check(topText.Texts.Count == 2 && topText.Texts[0].Text.Contains("Office") &&
            topText.Texts[1].Top + topText.Texts[1].Height <= topText.IndicatorTop,
            "TextTop places the label and state above the icon");
        layoutArgs[1] = "True";
        layoutArgs[^4] = "False";
        layoutArgs[^3] = "False";
        layoutArgs[^2] = "Auto";
        layoutArgs[^1] = "#224466";
        var centeredIcon = new RecordingCanvas();
        ((IDisplayImageCommand)toggle).RenderImage(Context(host, layoutArgs), centeredIcon);
        Check(centeredIcon.Texts.Count == 0 && centeredIcon.HasIndicator && centeredIcon.IndicatorTop > 20,
            "icon-only layout centers the icon");
        Check(centeredIcon.SymbolColor == new PluginColor(0x22, 0x44, 0x66),
            "custom icon color does not change text color");

        var shorthandCanvas = new RecordingCanvas();
        ((IDisplayImageCommand)toggle).RenderImage(Context(host, "light.office", "mdi:flash"), shorthandCanvas);
        Check(shorthandCanvas.Symbols.Contains("flash"), "lone icon value is read as the icon");

        // Layout zones never overlap: indicator, state text and the friendly name each own
        // a disjoint vertical band, even for a long friendly name.
        CheckLayout(activeCanvas, "short layout zones are disjoint");
        var longCanvas = new RecordingCanvas();
        Check(((IDisplayImageCommand)toggle).RenderImage(Context(host, "light.long_name"), longCanvas),
            "long friendly name renders");
        Check(longCanvas.TextDraws == 2, "long friendly name keeps the state text");
        CheckLayout(longCanvas, "long layout zones are disjoint");
        string friendlyName = longCanvas.Texts[1].Text;
        Check(friendlyName.Split('\n').Length <= 2, "friendly name wraps to at most two lines");
        Check(friendlyName.Contains('…'), "long friendly name is ellipsized instead of shrinking the font");

        // Push refresh is bounded and does not invalidate unrelated scene/script/button commands.
        await Task.Delay(200, timeout.Token);
        int refreshBase = host.Refreshes.Count;
        await server.PublishStateChangeAsync(timeout.Token);
        await UntilAsync(() => Task.FromResult(host.Refreshes.Count >= refreshBase + 9), timeout.Token);
        Check(!host.Refreshes.Skip(refreshBase).Contains("HomeAssistant.ActivateScene"), "light changes leave scene buttons alone");
        int burstBase = host.Refreshes.Count;
        int stateBase = host.StateRefreshes.Count;
        await server.PublishBurstAsync(timeout.Token);
        await Task.Delay(400, timeout.Token);
        Check(host.Refreshes.Count - burstBase == 9 &&
            host.Refreshes.Skip(burstBase).Count(c => c == CustomButtonCommand.Name) == 1 &&
            host.StateRefreshes.Skip(stateBase).SequenceEqual([CustomButtonCommand.Name]), "burst coalesces into one relevant refresh pass");

        var changedCanvas = new RecordingCanvas();
        ((IDisplayImageCommand)toggle).RenderImage(Context(host, "light.office"), changedCanvas);
        Check(changedCanvas.Symbols.Contains("lightbulb-off"),
            "rendering reflects the pushed state");

        plugin.Shutdown();
        var offlineCanvas = new RecordingCanvas();
        ((IDisplayImageCommand)toggle).RenderImage(Context(host, "light.office"), offlineCanvas);
        Check(offlineCanvas.Texts[0].Text == "Offline", "disconnection is distinct from off and missing state");
        var offlineConnection = new RecordingCanvas();
        connection.RenderImage(Context(host), offlineConnection);
        Check(offlineConnection.Texts.Any(text => text.Text == "Offline"),
            "connection tile shows disconnection after shutdown");
        Console.WriteLine("Home Assistant command smoke check passed.");
    }

    // Entity menu keys match the declared names; mirror host PR #309 precedence.
    private static string[] HostParameters(IPluginCommand command, MenuNode leaf) =>
        command.Descriptor.Parameters.Select(parameter =>
            leaf.Parameters.TryGetValue(parameter.Name, out string? value) ? value :
                parameter.DefaultValue ?? (parameter.ParameterType == typeof(bool) ? "False" : "")).ToArray();

    private static CommandContext Context(RecordingHost host, params string[] parameters) => new()
    {
        Parameters = parameters,
        Target = ButtonTargets.TouchButton,
        Host = host
    };

    private static int FreePort()
    {
        using var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        int port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        return port;
    }

    private static async Task UntilAsync(Func<Task<bool>> condition, CancellationToken cancellationToken)
    {
        while (!await condition()) await Task.Delay(20, cancellationToken);
    }

    private sealed record ServiceCall(string Domain, string Service, string? EntityId);

    private sealed class ControlServer(HttpListener listener, CancellationToken cancellationToken)
    {
        public JsonElement LastRequest { get; private set; }
        private int _registryRequests;
        private int _stateRequests;
        public int RegistryRequests => Volatile.Read(ref _registryRequests);
        public int StateRequests => Volatile.Read(ref _stateRequests);
        private readonly List<ServiceCall> _calls = [];
        private readonly TaskCompletionSource<int> _subscription = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private WebSocket? _socket;

        public IReadOnlyList<ServiceCall> Calls
        {
            get { lock (_calls) return _calls.ToArray(); }
        }

        /// <summary>Pushes a live <c>state_changed</c> event to the subscribed plugin.</summary>
        public async Task PublishStateChangeAsync(CancellationToken token) =>
            await PublishChangeAsync("2024-01-02T00:00:00+00:00", "off", token);

        /// <summary>Pushes several events back to back to exercise the trailing refresh coalescing.</summary>
        public async Task PublishBurstAsync(CancellationToken token)
        {
            for (int i = 1; i <= 3; i++)
                await PublishChangeAsync($"2024-01-02T00:00:0{i}+00:00", i % 2 == 0 ? "on" : "off", token);
        }

        private async Task PublishChangeAsync(string updated, string value, CancellationToken token)
        {
            int id = await _subscription.Task.WaitAsync(token);
            WebSocket socket = _socket ?? throw new InvalidOperationException("No subscribed socket.");
            await SendAsync(socket, new
            {
                id, type = "event",
                @event = new
                {
                    event_type = "state_changed",
                    time_fired = updated,
                    data = new
                    {
                        entity_id = "light.office",
                        old_state = State("light.office", "on", "Office Light"),
                        new_state = State("light.office", value, "Office Light", null, updated)
                    }
                }
            });
        }

        public async Task RunAsync()
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                HttpListenerContext context;
                try { context = await listener.GetContextAsync().WaitAsync(cancellationToken); }
                catch (Exception) { return; }

                WebSocket socket = (await context.AcceptWebSocketAsync(null)).WebSocket;
                _ = HandleAsync(socket);
            }
        }

        public async Task WaitForCallsAsync(int count, CancellationToken token)
        {
            while (true)
            {
                lock (_calls) if (_calls.Count >= count) return;
                await Task.Delay(20, token);
            }
        }

        private async Task HandleAsync(WebSocket socket)
        {
            _socket = socket;
            try
            {
                await SendAsync(socket, new { type = "auth_required" });
                using (JsonDocument auth = await ReadAsync(socket))
                {
                    if (auth.RootElement.GetProperty("type").GetString() != "auth") return;
                }
                await SendAsync(socket, new { type = "auth_ok" });

                while (!cancellationToken.IsCancellationRequested)
                {
                    using JsonDocument message = await ReadAsync(socket);
                    int id = message.RootElement.GetProperty("id").GetInt32();
                    switch (message.RootElement.GetProperty("type").GetString())
                    {
                        case "subscribe_events":
                            _subscription.TrySetResult(id);
                            await SendAsync(socket, new { id, type = "result", success = true, result = (object?)null });
                            break;
                        case "get_states":
                            Interlocked.Increment(ref _stateRequests);
                            await SendAsync(socket, new { id, type = "result", success = true, result = States() });
                            break;
                        case "frontend/get_icons":
                            object resources = message.RootElement.GetProperty("category").GetString() == "entity_component"
                                ? new { light = new { _ = new { @default = "mdi:lightbulb", state = new { off = "mdi:lightbulb-off" } } } }
                                : new { demo = new { light = new { lamp = new { state = new { on = "mdi:floor-lamp" } } } } };
                            await SendAsync(socket, new { id, type = "result", success = true, result = new { resources } });
                            break;
                        case "config/entity_registry/list":
                            Interlocked.Increment(ref _registryRequests);
                            await SendAsync(socket, new { id, type = "result", success = true, result = new object[]
                            {
                                new { entity_id = "light.office", area_id = "office", device_id = (string?)null,
                                    name = "Office Light", platform = "demo", translation_key = "lamp", icon = (string?)null, hidden_by = (string?)null,
                                    disabled_by = (string?)null, entity_category = (string?)null },
                                new { entity_id = "sensor.temp", area_id = "garden", device_id = (string?)null,
                                    name = "Temperature", icon = (string?)null, hidden_by = (string?)null,
                                    disabled_by = (string?)null, entity_category = (string?)null },
                                new { entity_id = "switch.kettle", area_id = (string?)null, device_id = "kettle-device",
                                    name = "Kettle", icon = "mdi:star", hidden_by = (string?)null,
                                    disabled_by = (string?)null, entity_category = (string?)null },
                                new { entity_id = "switch.hidden", area_id = "office", device_id = (string?)null,
                                    name = "Hidden", icon = (string?)null, hidden_by = "user",
                                    disabled_by = (string?)null, entity_category = (string?)null }
                            } });
                            break;
                        case "config/device_registry/list":
                            Interlocked.Increment(ref _registryRequests);
                            await SendAsync(socket, new { id, type = "result", success = true,
                                result = new[] { new { id = "kettle-device", area_id = "office" } } });
                            break;
                        case "config/area_registry/list":
                            Interlocked.Increment(ref _registryRequests);
                            await SendAsync(socket, new { id, type = "result", success = true,
                                result = new[] { new { area_id = "office", name = "Office" },
                                    new { area_id = "garden", name = "Garden" } } });
                            break;
                        case "call_service":
                            LastRequest = message.RootElement.Clone();
                            string domain = message.RootElement.GetProperty("domain").GetString() ?? "";
                            string service = message.RootElement.GetProperty("service").GetString() ?? "";
                            string? entityId = message.RootElement.TryGetProperty("target", out JsonElement target) &&
                                               target.TryGetProperty("entity_id", out JsonElement entity) && entity.ValueKind == JsonValueKind.String
                                ? entity.GetString()
                                : null;
                            lock (_calls) _calls.Add(new ServiceCall(domain, service, entityId));
                            await SendAsync(socket, new { id, type = "result", success = true, result = (object?)null });
                            break;
                        default:
                            await SendAsync(socket, new
                            {
                                id, type = "result", success = false,
                                error = new { code = "unsupported", message = "unsupported" }
                            });
                            break;
                    }
                }
            }
            catch (Exception)
            {
                // A closed socket is a normal end of the synthetic session.
            }
        }

        private static object[] States() =>
        [
            State("light.office", "on", "Office Light"),
            State("light.desk", "on", "Desk", "mdi:desk-lamp"),
            State("light.custom", "on", "Custom", "mdi:flash"),
            State("light.long_name", "on", "Bardzo Długa Nazwa Encji Testowej Do Sprawdzenia"),
            State("switch.kettle", "off", "Kettle"),
            State("switch.unavailable", "unavailable", "Unavailable Switch"),
            State("switch.unknown", "unknown", "Unknown Switch"),
            State("switch.hidden", "off", "Hidden"),
            State("scene.movie", "on", "Movie Night"),
            State("script.goodnight", "off", "Goodnight"),
            State("button.doorbell", "unknown", "Doorbell"),
            State("sensor.temp", "21", "Temperature", null, unit: "°C"),
            State("climate.hall", "heat", "Hall Climate"),
            State("cover.blind", "open", "Blind"),
            State("fan.office", "on", "Fan"),
            State("media_player.tv", "off", "TV"),
            State("lock.front", "locked", "Front Lock"),
            State("input_number.target", "20", "Target")
        ];

        private static object State(string entityId, string value, string friendlyName) =>
            State(entityId, value, friendlyName, null, "2024-01-01T00:00:00+00:00");

        private static object State(string entityId, string value, string friendlyName, string? icon,
            string updated = "2024-01-01T00:00:00+00:00", string? unit = null)
        {
            var attributes = new Dictionary<string, object> { ["friendly_name"] = friendlyName };
            if (entityId == "light.desk")
            {
                attributes["supported_color_modes"] = new[] { "color_temp" };
                attributes["min_color_temp_kelvin"] = 2200;
                attributes["max_color_temp_kelvin"] = 6500;
                attributes["brightness"] = 128;
            }
            if (entityId == "climate.hall")
            {
                attributes["supported_features"] = 385;
                attributes["temperature"] = 21.0;
                attributes["target_temp_step"] = 0.5;
                attributes["min_temp"] = 16.0;
                attributes["max_temp"] = 28.0;
                attributes["hvac_modes"] = new[] { "off", "heat", "cool" };
                attributes["swing_modes"] = new[] { "off", "vertical" };
                attributes["swing_horizontal_modes"] = new[] { "off", "horizontal" };
            }
            if (entityId == "cover.blind") attributes["supported_features"] = 15;
            if (entityId == "fan.office") attributes["supported_features"] = 49;
            if (entityId == "media_player.tv") attributes["supported_features"] = 16773;
            if (entityId == "lock.front") attributes["supported_features"] = 1;
            if (icon is not null) attributes["icon"] = icon;
            if (unit is not null) attributes["unit_of_measurement"] = unit;
            return new
            {
                entity_id = entityId, state = value,
                attributes,
                last_changed = updated,
                last_updated = updated
            };
        }

        private async Task SendAsync(WebSocket socket, object message) =>
            await socket.SendAsync(JsonSerializer.SerializeToUtf8Bytes(message), WebSocketMessageType.Text, true,
                cancellationToken);

        private async Task<JsonDocument> ReadAsync(WebSocket socket)
        {
            byte[] buffer = new byte[8192];
            using var message = new MemoryStream();
            while (true)
            {
                ValueWebSocketReceiveResult part = await socket.ReceiveAsync(buffer.AsMemory(), cancellationToken);
                if (part.MessageType == WebSocketMessageType.Close)
                    throw new IOException("client closed");
                message.Write(buffer, 0, part.Count);
                if (part.EndOfMessage) return JsonDocument.Parse(message.ToArray());
            }
        }
    }

    private sealed class RecordingHost : IPluginHost
    {
        private readonly RecordingLogger _logger = new();
        private readonly ConcurrentQueue<string> _refreshes = new();

        public IPluginLogger Logger => _logger;
        public RecordingLogger Recorder => _logger;
        public IReadOnlyList<string> Refreshes => _refreshes.ToArray();
        public IPluginSettings Settings { get; } = new FakeSettings();
        public string CurrentLanguage => "en";
        public string Tr(string english) => english;
        public FolderGridInfo FolderGrid => new(5, 3, 14);
        public DeviceInfo? ActiveDevice => null;
        public bool IsInExclusiveMode => false;
        public void RequestRequirementsRefresh() { }
        public void ExecuteCommand(string name, IReadOnlyList<string> parameters) => throw new NotSupportedException();
        public ConcurrentQueue<string> StateRefreshes { get; } = new();
        public void RefreshButtonStates(string commandName) => StateRefreshes.Enqueue(commandName);
        public void SetAvailable(bool available) { }
        public void RequestMenuRefresh() { }
        public void RequestSettingsRefresh() { }
        public bool Vibrate(HapticPattern pattern) => false;
        public IPluginInput Input => throw new NotSupportedException();
        public void RequestButtonRefresh(string commandName) => _refreshes.Enqueue(commandName);
        public void ExecuteCommand(string command) { }
        public IFolderProvider? OpenedFolder { get; private set; }
        public void OpenFolder(IFolderProvider provider) => OpenedFolder = provider;
        public bool OpenBrowser(string url) => false;
        public void OverlayTouchText(int slot, string text, TimeSpan duration) { }
        public int GetTouchSlotForRotary(int rotaryIndex) => -1;
        public bool RequestExclusiveMode(IExclusiveModeProvider provider) => false;
        public void ReleaseExclusiveMode(IExclusiveModeProvider provider) { }
        public IFullDisplayRenderSession? RequestFullDisplayRenderer(IFullDisplayRenderer renderer) => null;
        public IReadOnlyList<string> GetButtonStates(string commandName) => [];
        public string? GetActiveButtonState(string commandName) => null;
        public bool SetActiveButtonState(string commandName, string stateNameOrId) => false;
    }

    private sealed class RecordingLogger : IPluginLogger
    {
        private readonly ConcurrentQueue<string> _warnings = new();

        public IEnumerable<string> Warnings => _warnings;

        public void Info(string message) { }
        public void Warn(string message) => _warnings.Enqueue(message);
        public void Error(string message, Exception? exception = null) => _warnings.Enqueue(message);
    }

    private sealed class FakeSettings : IPluginSettings
    {
        private readonly Dictionary<string, object> _values = [];

        public T? Get<T>(string key, T? defaultValue = default) =>
            _values.TryGetValue(key, out object? value) && value is T typed ? typed : defaultValue;

        public void Set<T>(string key, T value) => _values[key] = value!;

        public bool Contains(string key) => _values.ContainsKey(key);

        public void Remove(string key) => _values.Remove(key);

        public IEnumerable<string> Keys => _values.Keys;

        public void Save() { }
    }

    /// <summary>Counts the drawing primitives the renderer uses without rasterizing anything.</summary>
    private sealed class RecordingCanvas : IRenderCanvas
    {
        public int Width { get; init; } = 90;
        public int Height { get; init; } = 90;
        public int TextDraws => Texts.Count;
        public int FilledCircles { get; private set; }
        public int OutlinedCircles { get; private set; }
        public List<TextBox> Texts { get; } = [];
        public List<string> Symbols { get; } = [];
        public int SymbolLeft { get; private set; }
        public int SymbolSize { get; private set; }
        public PluginColor SymbolColor { get; private set; }
        public int ImageDraws { get; private set; }
        public int IndicatorTop { get; private set; }
        public int IndicatorBottom { get; private set; }
        public bool HasIndicator { get; private set; }

        public void DrawText(string text, int x, int y, int width, int height, PluginColor color, float fontSize,
            bool bold = false, bool italic = false, bool centered = true, bool outlined = false,
            PluginColor outlineColor = default) => Texts.Add(new TextBox(text, x, y, height, fontSize, color));

        public void DrawText(string text, int x, int y, int width, int height, PluginColor color, float fontSize,
            TextHAlign hAlign, TextVAlign vAlign, bool bold = false, bool italic = false, bool outlined = false,
            PluginColor outlineColor = default) => Texts.Add(new TextBox(text, x, y, height, fontSize, color));

        public void FillCircle(int centerX, int centerY, int radius, PluginColor color)
        {
            FilledCircles++;
            TrackIndicator(centerY, radius);
        }

        public void DrawCircle(int centerX, int centerY, int radius, int strokeWidth, PluginColor color)
        {
            OutlinedCircles++;
            TrackIndicator(centerY, radius + strokeWidth);
        }

        private void TrackIndicator(int centerY, int extent)
        {
            HasIndicator = true;
            IndicatorTop = centerY - extent;
            IndicatorBottom = centerY + extent;
        }

        public void Clear(PluginColor color) { }
        public void FillRectangle(int x, int y, int width, int height, PluginColor color) { }
        public void DrawRectangle(int x, int y, int width, int height, int strokeWidth, PluginColor color) { }
        public void FillRoundedRectangle(int x, int y, int width, int height, int radius, PluginColor color) { }
        public void DrawRoundedRectangle(int x, int y, int width, int height, int radius, int strokeWidth, PluginColor color) { }
        public void FillEllipse(int x, int y, int width, int height, PluginColor color) { }
        public void DrawEllipse(int x, int y, int width, int height, int strokeWidth, PluginColor color) { }
        public void DrawArc(int x, int y, int width, int height, float startAngle, float sweepAngle, int strokeWidth, PluginColor color) { }
        public void FillArc(int x, int y, int width, int height, float startAngle, float sweepAngle, PluginColor color) { }
        public void DrawLine(int x1, int y1, int x2, int y2, int strokeWidth, PluginColor color) { }
        public float MeasureText(string text, float fontSize, bool bold = false, bool italic = false) =>
            text.Sum(character => character == ' ' ? fontSize * 0.3f : fontSize * 0.6f);
        public void DrawSymbol(string symbolId, int x, int y, int width, int height, PluginColor tint)
        {
            Symbols.Add(symbolId);
            SymbolColor = tint;
            SymbolLeft = x;
            SymbolSize = width;
            HasIndicator = true;
            IndicatorTop = y;
            IndicatorBottom = y + height;
        }
        public void DrawSymbol(string symbolId, int x, int y, int width, int height, SymbolStyle style) { }
        public void DrawImage(byte[] imageBytes, int x, int y, int width, int height) => ImageDraws++;
        public void DrawImage(byte[] imageBytes, int x, int y, int width, int height, byte opacity, PluginColor tint = default) => ImageDraws++;
        public void PushTransform() { }
        public void PopTransform() { }
        public void Translate(float dx, float dy) { }
        public void Rotate(float degrees) { }
        public void Scale(float sx, float sy) { }
    }

    private static void Check(bool condition, string name)
    {
        if (!condition) throw new Exception($"Failed: {name}");
    }

    private static void CheckLayout(RecordingCanvas canvas, string name, bool requireIndicator = true)
    {
        if (requireIndicator) Check(canvas.HasIndicator, $"{name} (indicator)");
        Check(canvas.Texts.Count == 2, $"{name} (state and name texts)");
        if (canvas.HasIndicator) Check(canvas.IndicatorBottom <= canvas.Texts[0].Top, $"{name} (indicator above state)");
        Check(canvas.Texts[0].Top + canvas.Texts[0].Height <= canvas.Texts[1].Top,
            $"{name} (state above name)");
        Check(canvas.Texts[1].Top + canvas.Texts[1].Height <= canvas.Height,
            $"{name} (name inside the button)");
    }

    private sealed record TextBox(string Text, int Left, int Top, int Height, float FontSize, PluginColor Color);
}
