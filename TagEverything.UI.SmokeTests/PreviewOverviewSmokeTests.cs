using System.Windows;
using System.Windows.Controls;
using Microsoft.EntityFrameworkCore;
using TagEverything.Core.Data;
using TagEverything.Core.Models;
using TagEverything.Core.Services;
using TagEverything.UI.Controls;
using TagEverything.UI.Views;

internal static partial class Program
{
    private static void ClickOverviewImage(QuickPreviewWindow window, int index)
    {
        var overview = (ListBox)window.FindName("OverviewImages");
        overview.ScrollIntoView(overview.Items[index]);
        window.UpdateLayout();
        PumpUntil(() => overview.ItemContainerGenerator.ContainerFromIndex(index) is FrameworkElement item &&
            item.IsVisible && Descendants<Button>(item).Any());
        var container = (FrameworkElement)overview.ItemContainerGenerator.ContainerFromIndex(index);
        Descendants<Button>(container).Single().RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Require(!window.IsOverview && window.CurrentPreviewNumber == index + 1,
            "Overview click enters detail at the clicked image index");
    }

    private static void ClosePreviewCompletely(QuickPreviewWindow window)
    {
        if (!window.IsOverview && window.IsVisible)
            ((Button)window.FindName("ClosePreviewButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        window.Close();
    }

    private static void CheckPreviewOverviewVariants(Window main, FileRecord target, string root, byte[] validImage)
    {
        void SetGallery(byte[] data)
        {
            using var db = new LibraryDbContext(root);
            db.Files.Where(f => f.Id == target.Id).ExecuteUpdate(s => s.SetProperty(f => f.PreviewImagesData, data));
        }
        SetGallery(PreviewImagePack.Encode(Enumerable.Range(0, 72).Select(i => new PreviewImage(validImage, i * .5)).ToArray())!);
        var many = new QuickPreviewWindow(target, root) { Owner = main };
        try
        {
            many.Show();
            var overview = (ListBox)many.FindName("OverviewImages");
            PumpUntil(() => overview.Items.Count == 72);
            many.UpdateLayout();
            var realized = Enumerable.Range(0, overview.Items.Count).Count(i => overview.ItemContainerGenerator.ContainerFromIndex(i) != null);
            Require(many.IsOverview && realized > 0 && realized < 72, "All images are available while offscreen overview cards are virtualized");
            ClickOverviewImage(many, 71);
            var panel = Descendants<VirtualizingTilePanel>(overview).Single();
            var offset = panel.VerticalOffset;
            Require(offset > 0 && ((TextBlock)many.FindName("PositionText")).Text.Contains("35.5 秒"),
                "A thumbnail beyond the first viewport opens the correct video frame");
            ((Button)many.FindName("ClosePreviewButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            many.UpdateLayout();
            Require(many.IsOverview && overview.SelectedIndex == 71 && Math.Abs(panel.VerticalOffset - offset) < 1,
                "Returning to a large overview preserves selection and scroll position");
            RaiseKey(many, System.Windows.Input.Key.Enter);
            Require(!many.IsOverview && many.CurrentPreviewNumber == 72, "Enter opens the selected overview image");
            RaiseKey(many, System.Windows.Input.Key.Space);
            Require(many.IsOverview, "Space returns from a large preview to the overview");
        }
        finally { ClosePreviewCompletely(many); }

        SetGallery(PreviewImagePack.Encode([new(new byte[] { 1, 2, 3 }), new(validImage, 2)])!);
        var damaged = new QuickPreviewWindow(target, root) { Owner = main };
        try
        {
            damaged.Show();
            PumpUntil(() => damaged.PreviewCount == 2);
            ClickOverviewImage(damaged, 0);
            Require(((Image)damaged.FindName("PreviewImageView")).Source == null &&
                ((TextBlock)damaged.FindName("PreviewMessage")).Text.Contains("无法读取"),
                "An unreadable image has a clear error without losing the overview");
            ((Button)damaged.FindName("ClosePreviewButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            ClickOverviewImage(damaged, 1);
            Require(((Image)damaged.FindName("PreviewImageView")).Source != null, "A damaged thumbnail does not prevent viewing other images");
        }
        finally { ClosePreviewCompletely(damaged); }

        var owner = new Window { Width = 600, Height = 400, ShowInTaskbar = false };
        owner.Show();
        var owned = new QuickPreviewWindow(target, root) { Owner = owner };
        try
        {
            owned.Show();
            PumpUntil(() => owned.PreviewCount == 2);
            ClickOverviewImage(owned, 1);
            owner.Close();
            Require(!owned.IsVisible, "Closing the owning window also closes a detail preview");
        }
        finally { ClosePreviewCompletely(owned); owner.Close(); }
        Console.WriteLine("PASS preview overview: all images, selected-frame entry, close/keyboard return, scroll retention, virtualization, damaged frames and owner shutdown.");
    }
}
