using System.Reflection;
using System.Text.Json.Nodes;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using OpenXLR.UI;
using OpenXLR.UI.Layout;
using OpenXLR.UI.Localization;
using OpenXLR.UI.Skinning;
using static OpenXLR.Tests.WindowLayoutTests;

namespace OpenXLR.Tests;

/// <summary>
/// An application channel's plugin chain in the classic tiles and in the mix
/// matrix: one button per application channel, under its sends in a tile and
/// in the effects part of a row, lit while a plugin processes; none against a
/// daemon that reports no width. The send rows still line up. Run from the
/// window layout tests, on their UI thread, with preferences of its own.
/// </summary>
internal static class ChannelInsertsWindowTests
{
    private static string Fixture(bool reportsWidth = true)
    {
        string Width(string value) => reportsWidth ? $",\"chainWidth\":{value}" : "";
        return $$$"""
            {"mixes":[{"id":"monitor","name":"Monitor A","kind":"monitor"},{"id":"stream","name":"Stream","kind":"virtualMic"}],
             "channels":[{"id":"xlr1","name":"XLR 1","hardware":true,"volume":0.9,"levels":{"monitor":1,"stream":1}{{{Width("1")}}}},
                         {"id":"game","name":"Game","volume":1,"levels":{"monitor":0.5,"stream":0.5}{{{Width("2")}}}},
                         {"id":"sfx","name":"SFX","volume":0.8,"levels":{"monitor":0.8,"stream":0.3}{{{Width("2")}}}}],
             "inserts":{"sfx":[{"insert":{"id":"a","plugin":"comp","kind":"lv2","label":"Compressor Stereo","params":{} } },
                               {"insert":{"id":"b","plugin":"limit","kind":"lv2","label":"Limiter Stereo","params":{},"bypass":true} } ] } }
            """;
    }

    internal static void Check()
    {
        string dir = Directory.CreateTempSubdirectory("openxlr-channel-inserts-").FullName;
        string? config = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
        SkinEntry skin = SkinService.Current;
        bool touch = SkinService.TouchControls;
        MainWindow? window = null;
        try
        {
            Environment.SetEnvironmentVariable("XDG_CONFIG_HOME", dir);
            window = new MainWindow(new DaemonClient("ws://127.0.0.1:1/ws"));
            StopConnecting(window);
            var model = (MainViewModel)window.DataContext!;
            Apply(model, Fixture());
            window.Show();
            Wear(SkinPackage.DefaultId);
            foreach (bool enlarged in new[] { false, true })
            {
                SkinService.ApplyControlSizing(enlarged);
                foreach (double width in new[] { 640d, 1040 })
                {
                    Layout(window, width, 1400);
                    string where = $"{(enlarged ? "touch" : "standard")} at {width}";
                    Button[] buttons = Buttons(window, "ChannelInserts");
                    Assert.Equal(["game", "sfx"], buttons.Select(Id));
                    foreach (Button button in buttons) AssertInside(button, Tile(button));
                    ChannelTileAlignmentWindowTests.AssertSendRowsLineUp(window, where);
                    Capture(window, $"channel-inserts-tiles-{(enlarged ? "touch" : "standard")}-{width}");
                }
            }
            SkinService.ApplyControlSizing(false);
            Layout(window, 1040, 900);
            Button sfx = Buttons(window, "ChannelInserts").Single(b => Id(b) == "sfx");
            Assert.Contains("fxOn", sfx.Classes);
            Assert.Equal(Localizer.Format("InsertsCount", 2), sfx.Content);
            Assert.Equal(Localizer.Format("InsertsTitle", "SFX"), AutomationProperties.GetName(sfx));
            Assert.Equal(Localizer.Text("ChannelChainHint"), ToolTip.GetTip(sfx));
            Assert.DoesNotContain("fxOn", Buttons(window, "ChannelInserts").Single(b => Id(b) == "game").Classes);

            sfx.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            MixInsertsWindow chain = Assert.Single(window.OwnedWindows.OfType<MixInsertsWindow>());
            Assert.Same(model.Channels.Single(c => c.Id == "sfx").Inserts, chain.DataContext);
            Assert.False(chain.FindControl<Button>("MicSetup")!.IsEffectivelyVisible);
            Capture(chain, "channel-inserts-chain");
            chain.Close();

            foreach (string id in new[] { "wave", "vfd-amber" })
            {
                Wear(id);
                foreach (double width in new[] { 1040d, 1600 })
                {
                    Layout(window, width, 900);
                    Button[] rows = Buttons(window, "MatrixCaptureInserts");
                    Assert.Equal(["game", "sfx"], rows.Select(b => ((MatrixRowViewModel)b.DataContext!).Channel.Id));
                    foreach (Button button in rows)
                    {
                        AssertInside(button, window);
                        Assert.Equal(Localizer.Text("ChannelChainHint"), ToolTip.GetTip(button));
                    }
                    Assert.Contains("fxOn", rows[1].Classes);
                    Capture(window, $"channel-inserts-{id}-{width}");
                }
            }

            // An older daemon: no button in either layout, and none left over.
            Apply(model, Fixture(reportsWidth: false));
            Layout(window, 1040, 900);
            Assert.Empty(Buttons(window, "MatrixCaptureInserts"));
            Wear(SkinPackage.DefaultId);
            Layout(window, 1040, 900);
            Assert.Empty(Buttons(window, "ChannelInserts"));
        }
        finally
        {
            window?.Close();
            SkinService.Apply(skin);
            SkinService.ApplyControlSizing(touch);
            Environment.SetEnvironmentVariable("XDG_CONFIG_HOME", config);
            Directory.Delete(dir, recursive: true);
        }
    }

    private static string Id(Control control) => ((ChannelViewModel)control.DataContext!).Id;

    private static Border Tile(Control control) => control.GetVisualAncestors().OfType<Border>().First(b => b.Name == "ClassicChannelTile");

    private static Button[] Buttons(TopLevel root, string name)
        => [.. root.GetVisualDescendants().OfType<Button>().Where(b => b.Name == name && b.IsEffectivelyVisible)];

    private static void Apply(MainViewModel model, string state)
        => typeof(MainViewModel).GetMethod("ApplyMixer", BindingFlags.NonPublic | BindingFlags.Instance)!
            .Invoke(model, [JsonNode.Parse(state)]);

    private static void Wear(string id)
    {
        SkinEntry entry = id == SkinPackage.DefaultId ? new SkinEntry(SkinPackage.Default, []) : SkinCatalog.Find(id)!;
        Assert.Empty(entry.Errors);
        Assert.Empty(SkinService.Apply(entry));
        Dispatcher.UIThread.RunJobs();
    }
}
