using System.Diagnostics;
using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Sesame;
using Sesame.Deck.Input;
using Sesame.Services;
using Sesame.Services.Mii;

internal static class Check
{
    [STAThread]
    public static void Main()
    {
        AppBuilder.Configure<Sesame.Deck.App>().UsePlatformDetect().SetupWithoutStarting();
        CheckEditor(MiiTargetKind.Wii);
        CheckEditor(MiiTargetKind.Eden);
    }

    private static void CheckEditor(MiiTargetKind kind)
    {
        // A disconnected client and in-memory records keep this test away from any real database.
        using var client = new DeckClient();
        var view = new MiiView();
        var host = new Window
        {
            Width = 1080, Height = 555, Position = new PixelPoint(-5000, -5000),
            ShowActivated = false, ShowInTaskbar = false, Content = view, Opacity = 0
        };
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        T Control<T>(string name) where T : Control => view.FindControl<T>(name)!;
        MiiTargetState State() => (MiiTargetState)typeof(MiiView).GetField("_state", flags)!.GetValue(view)!;
        static void Pump() => Dispatcher.UIThread.RunJobs();
        void Click(string name)
        {
            Control<Button>(name).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Pump();
        }

        try
        {
            view.Attach(client);
            view.StatusChanged += Console.WriteLine;
            host.Show();
            Pump();
            Control<ComboBox>("TargetBox").SelectedIndex = kind == MiiTargetKind.Wii ? 0 : 1;
            Pump();
            var service = new MiiService(client);
            var database = kind == MiiTargetKind.Wii
                ? MiiFormatWii.CreateEmptyDatabase() : MiiFormatSwitch.CreateEmptyDatabase();
            var empty = new MiiTargetState(new MiiOperationSnapshot(kind, "/test", "id", "host"),
                MiiCapability.ReadOnlyVerified, "ok", database, "fixture", []);
            var live = service.AddBasicDraft(empty, "Orbit") with { IsDraft = false };
            foreach (var field in new[] { "_state", "_liveState" })
                typeof(MiiView).GetField(field, flags)!.SetValue(view, live);
            typeof(MiiView).GetMethod("SelectLoadedSlot", flags)!.Invoke(view, [live, null]);
            Pump();
            if (view.HasDraft) throw new Exception("Loading created an unexpected draft.");

            Control<TextBox>("NameBox").Text = "Rae";
            Pump();
            if (!view.HasDraft || State().Slots[0].Name != "Rae") throw new Exception("Edit failed.");
            Click("DuplicateBtn");
            if (State().Slots.Count != 2) throw new Exception("Duplicate failed.");
            Click("UndoBtn");
            if (State().Slots.Count != 1) throw new Exception("Undo failed.");
            Click("RedoBtn");
            if (State().Slots.Count != 2) throw new Exception("Redo failed.");
            Control<TextBox>("MiiQuery").Text = "Rae";
            Pump();
            if (Control<ListBox>("MiiList").ItemCount != 1) throw new Exception("Filter failed.");
            Control<TextBox>("MiiQuery").Clear();
            Pump();

            var parts = Control<ComboBox>("PartsBox");
            if (parts.ItemCount < 12) throw new Exception("Part sections are missing.");
            parts.SelectedIndex = 0;
            for (var i = 1; i <= parts.ItemCount; i++)
            {
                view.HandlePad(PadAction.NextTab);
                Pump();
                if (parts.SelectedIndex != i % parts.ItemCount) throw new Exception("Controller navigation failed.");
            }

            Click("RandomizeBtn");
            var watch = Stopwatch.StartNew();
            while (true)
            {
                Pump();
                if (Control<Image>("Avatar").Source != null &&
                    Control<ListBox>("HairGallery").Items.OfType<MiiChoice>().Count(x => x.Thumbnail != null) > 5)
                    break;
                if (watch.Elapsed.TotalSeconds > 35) throw new Exception("Avatar or gallery preview unavailable.");
                Thread.Sleep(30);
            }
            if (live.Slots.Count != 1 || live.Slots[0].Name != "Orbit") throw new Exception("Draft changed live data.");
            Console.WriteLine($"{kind} interactive Mii OK");
        }
        finally
        {
            view.ShutDown();
            host.Close();
        }
    }
}
