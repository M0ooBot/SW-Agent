using System.Globalization;
using System.Windows;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using SwAgent.Bridge.Knowledge;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;
using Brushes = System.Windows.Media.Brushes;
using Color = System.Windows.Media.Color;
using SelectionChangedEventArgs = System.Windows.Controls.SelectionChangedEventArgs;

namespace SwAgent.Bridge.Tray;

internal partial class KnowledgeReviewWindow : Window
{
    private static readonly SolidColorBrush Added = Tint(219, 242, 222);
    private static readonly SolidColorBrush Removed = Tint(251, 220, 220);
    private readonly KnowledgeUpdater _updater;
    private KnowledgeReview? _review;
    private bool _installing;

    public KnowledgeReviewWindow(KnowledgeUpdater updater, bool activate)
    {
        _updater = updater;
        InitializeComponent();
        ShowActivated = activate;
        PreviewKeyDown += KeyPressed;
    }

    public KnowledgeReview? Review => _review;

    public void Render(KnowledgeReview? review, string? message)
    {
        if (review is null)
        {
            Header.Text = "No knowledge update is waiting for review.";
            Notes.Document = new FlowDocument();
        }
        else
        {
            var released = DateTimeOffset.TryParse(review.PublishedAt, CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
                ? $", released {date.UtcDateTime.ToString("d MMMM yyyy", CultureInfo.CurrentCulture)}"
                : string.Empty;
            Header.Text = $"SW-Macro-Database {review.Version}{released}. Installed: {review.InstalledVersion ?? "none"}.";
            Notes.Document = ReleaseNotes(review.Notes);
        }
        _review = review;
        Scripts.ItemsSource = review?.Scripts;
        Scripts.SelectedIndex = review?.Scripts.Count > 0 ? 0 : -1;
        InstallButton.IsEnabled = review is not null && !_installing;
        ShowMessage(message);
    }

    public void ShowMessage(string? message)
    {
        Feedback.Text = message ?? string.Empty;
        Feedback.Visibility = string.IsNullOrWhiteSpace(message) ? Visibility.Collapsed : Visibility.Visible;
    }

    private void ScriptSelected(object sender, SelectionChangedEventArgs e)
    {
        if (CodeBox is null)
            return; // DataGrid can fire during InitializeComponent.
        var script = Scripts.SelectedItem as ReviewScript;
        CodeBox.Text = script?.Code ?? string.Empty;
        MetadataBox.Text = script?.Metadata ?? string.Empty;
        CodeBox.ScrollToHome();
        MetadataBox.ScrollToHome();
        if (script?.PreviousCode is { } old && script.PreviousMetadata is { } oldMetadata)
        {
            ChangesTab.Visibility = Visibility.Visible;
            var lines = ReviewDiff.Lines(old, script.Code, "script.csx")
                .Concat(ReviewDiff.Lines(oldMetadata, script.Metadata, "script.json"));
            var paragraph = new Paragraph { Margin = new Thickness(0) };
            foreach (var line in lines)
            {
                if (paragraph.Inlines.Count > 0)
                    paragraph.Inlines.Add(new LineBreak());
                var run = new Run(line.Prefix == ' ' ? " " + line.Text : line.Prefix + line.Text);
                if (line.Prefix is '+' or '-')
                {
                    run.Background = line.Prefix == '+' ? Added : Removed;
                    run.Foreground = Brushes.Black;
                }
                paragraph.Inlines.Add(run);
            }
            DiffBox.Document = new FlowDocument(paragraph) { PagePadding = new Thickness(0) };
        }
        else
        {
            if (ChangesTab.IsSelected)
                SourceTabs.SelectedIndex = 0;
            ChangesTab.Visibility = Visibility.Collapsed;
            DiffBox.Document = new FlowDocument();
        }
    }

    private static FlowDocument ReleaseNotes(string notes)
    {
        var document = new FlowDocument { PagePadding = new Thickness(0) };
        foreach (var text in notes.ReplaceLineEndings("\n").Split('\n'))
        {
            var line = text.TrimStart();
            var heading = line.TrimStart('#');
            if (line.Length != heading.Length && heading.StartsWith(' '))
            {
                document.Blocks.Add(new Paragraph(new Bold(new Run(heading.TrimStart()))) { Margin = new Thickness(0, 0, 0, 4) });
                continue;
            }
            var list = line.StartsWith("- ", StringComparison.Ordinal);
            document.Blocks.Add(new Paragraph(new Run(list ? "• " + line[2..] : text))
            {
                Margin = new Thickness(list ? 14 : 0, 0, 0, 1),
            });
        }
        return document;
    }

    private void KeyPressed(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape || _installing)
            return;
        e.Handled = true;
        LaterClick(sender, e);
    }

    private void LaterClick(object sender, RoutedEventArgs e)
    {
        _updater.Later();
        Close();
    }

    private async void InstallClick(object sender, RoutedEventArgs e)
    {
        if (_review is not { } shown || _installing)
            return;

        _installing = true;
        InstallButton.IsEnabled = false;
        LaterButton.IsEnabled = false;
        ShowMessage($"Installing {shown.Version}…");
        try
        {
            var issue = await _updater.InstallPendingAsync(shown.Version, shown.PackageHash).ConfigureAwait(true);
            if (!IsVisible)
                return;
            if (issue is null)
                Close();
            else
                ShowMessage(issue);
        }
        finally
        {
            _installing = false;
            InstallButton.IsEnabled = _review is not null;
            LaterButton.IsEnabled = true;
        }
    }

    private static SolidColorBrush Tint(byte red, byte green, byte blue)
    {
        var brush = new SolidColorBrush(Color.FromRgb(red, green, blue));
        brush.Freeze();
        return brush;
    }
}
