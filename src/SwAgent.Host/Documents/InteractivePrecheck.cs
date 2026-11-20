using System.Diagnostics;
using SolidWorks.Interop.sldworks;
using SwAgent.Internal;
using SwAgent.Win32.Windows;

namespace SwAgent.Host.Documents;

/// <summary>Run immediately before UI mutation on the worker STA. Passive in-place reads bypass it.</summary>
internal static class InteractivePrecheck
{
    private const int NoCommand = -3; // swCommands_NoCommand

    internal static string? FindBusy(ISldWorks app, int pid, bool hiddenOpen = false)
    {
        using var process = Process.GetProcessById(pid);
        var window = InteractiveWindows.FindBusy(pid, process.MainWindowHandle, hiddenOpen);
        if (window is not null || hiddenOpen)
            return window;

        app.GetRunningCommandInfo(out int command, out string title, out _);
        if (command != NoCommand)
            return string.IsNullOrWhiteSpace(title) ? $"SolidWorks command {command}" : $"{title} (command {command})";

        var active = app.ActiveDoc;
        try
        {
            if (active is not ModelDoc2 model)
                return null;
            if (model is not DrawingDoc)
            {
                var sketch = model.GetActiveSketch2();
                try
                {
                    if (sketch is not null)
                        return "active sketch";
                }
                finally { ComObjects.Release(sketch); }
            }
            return model.IsEditingSelf() ? null : "component edited in context";
        }
        finally { ComObjects.Release(active); }
    }
}
