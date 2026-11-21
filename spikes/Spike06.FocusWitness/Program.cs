using System.Text.Json;

namespace SwAgent.FocusWitness;

internal static class Program
{
    private const string Marker = "modal witness 42";

    [STAThread]
    private static int Main(string[] args)
    {
        if (args.Length is not (1 or 3) || !Path.IsPathFullyQualified(args[0]) || File.Exists(args[0]))
            return 2;
        var evidence = args[0];
        ApplicationConfiguration.Initialize();
        using var form = new Form
        {
            Text = "SW-Agent Modal Focus Witness",
            StartPosition = FormStartPosition.CenterScreen,
            ClientSize = new Size(410, 180),
        };
        if (args.Length == 3)
        {
            if (!int.TryParse(args[1], out var x) || !int.TryParse(args[2], out var y))
                return 2;
            form.StartPosition = FormStartPosition.Manual;
            form.Location = new Point(x - form.Width / 2, y - form.Height / 2);
        }
        var label = new Label
        {
            Text = "Disposable test window. Type the requested marker in the box.",
            AutoSize = true,
            Location = new Point(14, 16),
        };
        var input = new TextBox
        {
            Location = new Point(14, 50),
            Size = new Size(380, 80),
            Multiline = true,
            AccessibleName = "Modal focus test text",
        };
        form.Controls.Add(label);
        form.Controls.Add(input);
        DateTimeOffset? shownAt = null;
        DateTimeOffset? typedAt = null;
        form.Shown += (_, _) =>
        {
            shownAt = DateTimeOffset.UtcNow;
            Record();
            _ = input.Focus();
        };
        input.TextChanged += (_, _) =>
        {
            if (typedAt is null && input.Text.Contains(Marker, StringComparison.Ordinal))
            {
                typedAt = DateTimeOffset.UtcNow;
                Record();
            }
        };
        Application.Run(form);
        return 0;

        void Record() => File.WriteAllText(evidence, JsonSerializer.Serialize(new
        {
            pid = Environment.ProcessId, hwnd = form.Handle.ToInt64(), title = form.Text,
            shownAt, typedAt, typedMarker = typedAt is not null,
        }, JsonSerializerOptions.Web));
    }
}
