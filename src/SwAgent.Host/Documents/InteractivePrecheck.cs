using System.Diagnostics;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swcommands;
using SwAgent.Internal;
using SwAgent.Win32.Windows;

namespace SwAgent.Host.Documents;

/// <summary>Run immediately before UI mutation on the worker STA. Passive in-place reads bypass it.</summary>
internal static class InteractivePrecheck
{
    internal static string? FindOpenFailureDialog(int pid)
    {
        using var process = Process.GetProcessById(pid);
        return InteractiveWindows.FindBusy(pid, process.MainWindowHandle, hiddenOpen: true, includeMeasure: false);
    }

    internal static string? FindBusy(ISldWorks app, int pid, bool hiddenOpen = false)
    {
        using var process = Process.GetProcessById(pid);
        var window = InteractiveWindows.FindBusy(pid, process.MainWindowHandle, hiddenOpen);
        if (window is not null || hiddenOpen)
            return window;

        app.GetRunningCommandInfo(out int command, out string title, out _);
        if (command != (int)swCommands_e.swCommands_NoCommand)
        {
            var name = Enum.GetName((swCommands_e)command) ?? "SolidWorks command";
            return string.IsNullOrWhiteSpace(title) ? $"{name} ({command})" : $"{title} ({name}, {command})";
        }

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
            if (model.IsEditingSelf())
                return null;
            var component = (model as AssemblyDoc)?.GetEditTargetComponent();
            try
            {
                return component is Component2 edited
                    ? $"component '{edited.Name2}' edited in context"
                    : "component edited in context";
            }
            finally { ComObjects.Release(component); }
        }
        finally { ComObjects.Release(active); }
    }
}
