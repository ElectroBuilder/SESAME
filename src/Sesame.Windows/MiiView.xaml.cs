using System.IO;
using System.ComponentModel;
using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Input;
using System.Windows.Threading;
using Microsoft.Win32;
using Sesame.Services;
using Sesame.Services.Mii;

namespace Sesame;

public partial class MiiView
{
    private void InitPlatform()
    {
        if (Application.Current is { } app) app.Exit += (_, _) => ShutDown();
    }

    private static void ShowControl(UIElement control, bool visible) =>
        control.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;

    private static bool IsActiveGallery(ListBox gallery) => gallery.IsVisible;
    private static bool IsShown(UIElement control) => control.Visibility == Visibility.Visible;

    private void SetPreview(ImageSource? image) => AvatarPreview.RenderedImage = image;

    private void FilterCards(string query) =>
        MiiList.Items.Filter = item => item is MiiCard card && card.Name.Contains(query, StringComparison.OrdinalIgnoreCase);

    private DispatcherOperation Defer(Action action) => Dispatcher.BeginInvoke(DispatcherPriority.DataBind, action);

    private Task<bool> AskAsync(string title, string message) => Task.FromResult(
        MessageBox.Show(Window.GetWindow(this), message, title, MessageBoxButton.YesNo, MessageBoxImage.Warning,
            MessageBoxResult.No) == MessageBoxResult.Yes);

    private Task TellAsync(string title, string message)
    {
        MessageBox.Show(Window.GetWindow(this), message, title);
        return Task.CompletedTask;
    }

    private Task<byte[]?> PickRecordAsync()
    {
        var dialog = new OpenFileDialog { Title = "Import exact Mii record", Filter = "Mii records (*.mii;*.miigx)|*.mii;*.miigx|All files (*.*)|*.*" };
        if (dialog.ShowDialog(Window.GetWindow(this)) != true) return Task.FromResult<byte[]?>(null);
        using var file = File.OpenRead(dialog.FileName);
        return Task.FromResult<byte[]?>(ReadRecord(file));
    }

    private Task<bool> SaveFileAsync(string title, string name, byte[] bytes)
    {
        var dialog = new SaveFileDialog { Title = title, FileName = name, Filter = "All files (*.*)|*.*" };
        if (dialog.ShowDialog(Window.GetWindow(this)) != true) return Task.FromResult(false);
        File.WriteAllBytes(dialog.FileName, bytes);
        return Task.FromResult(true);
    }

    public bool CanLeave()
    {
        FlushPendingEditorChange();
        return (_state?.IsDraft != true && !_invalidEdit) || MessageBox.Show(Window.GetWindow(this),
            "Discard unsaved Mii changes and leave this session?", "Mii draft",
            MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes;
    }

    private void ConfigureAdjustments(MiiTargetKind kind)
    {
        _adjustments.Clear();
        BodyAdjustments.Children.Clear();
        EyesAdjustments.Children.Clear();
        DetailsAdjustments.Children.Clear();
        foreach (var field in MiiAdjustment.For(kind))
        {
            var panel = field.Section switch
            {
                "Body" => BodyAdjustments,
                "Eyes" => EyesAdjustments,
                _ => DetailsAdjustments
            };
            var slider = new Slider
            {
                Minimum = field.Minimum, Maximum = field.Maximum, TickFrequency = 1,
                IsSnapToTickEnabled = true, SmallChange = 1, Margin = new Thickness(0, 5, 0, 16)
            };
            System.Windows.Automation.AutomationProperties.SetName(slider, field.Label);
            var row = new DockPanel();
            var value = new TextBlock();
            value.SetResourceReference(ForegroundProperty, "Accent");
            value.SetBinding(TextBlock.TextProperty, new System.Windows.Data.Binding("Value") { Source = slider });
            DockPanel.SetDock(value, Dock.Right);
            row.Children.Add(value);
            row.Children.Add(new TextBlock { Text = field.Label });
            panel.Children.Add(row);
            panel.Children.Add(slider);
            slider.ValueChanged += ShapeChanged;
            _adjustments.Add((field, slider));
        }
    }

    private static ImageSource CropFace(ImageSource source)
    {
        if (source is not BitmapSource bitmap) return source;
        var width = Math.Max(1, Math.Min(bitmap.PixelWidth, bitmap.PixelWidth * 2 / 3));
        var height = Math.Max(1, Math.Min(bitmap.PixelHeight, bitmap.PixelHeight * 2 / 3));
        var x = Math.Max(0, (bitmap.PixelWidth - width) / 2);
        var y = Math.Max(0, bitmap.PixelHeight / 10);
        if (y + height > bitmap.PixelHeight) y = bitmap.PixelHeight - height;
        var crop = new CroppedBitmap(bitmap, new Int32Rect(x, y, width, height));
        crop.Freeze();
        return crop;
    }

}
