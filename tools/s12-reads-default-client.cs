// The second SolidWorks client of tools/s12-reads-default-live-check.py: another process than SW-Agent's worker, with the typed
// interop, on the disposable SolidWorks only. Every line it logs is "<UTC ticks>|<text>". Compiled by Windows PowerShell (C# 5).
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Linq.Expressions;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Threading;
using System.Windows.Forms;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swcommands;

public static class Client
{
    [DllImport("ole32.dll")] static extern int GetRunningObjectTable(int reserved, out IRunningObjectTable table);
    [DllImport("ole32.dll")] static extern int CreateBindCtx(int reserved, out IBindCtx context);

    static ISldWorks Attach(int pid)
    {
        IRunningObjectTable table; GetRunningObjectTable(0, out table); IEnumMoniker all; table.EnumRunning(out all);
        IBindCtx context; CreateBindCtx(0, out context); var one = new IMoniker[1];
        while (all.Next(1, one, IntPtr.Zero) == 0)
        {
            string shown; one[0].GetDisplayName(context, null, out shown);
            if (shown == "SolidWorks_PID_" + pid) { object found; table.GetObject(one[0], out found); return (ISldWorks)found; }
        }
        throw new InvalidOperationException("The disposable SolidWorks is not in the running object table.");
    }

    static ModelDoc2 Doc(ISldWorks sw, string path)
    {
        var doc = (ModelDoc2)sw.GetOpenDocumentByName(path);
        if (doc == null) throw new InvalidOperationException(path + " is not open.");
        return doc;
    }

    static void Activate(ISldWorks sw, ModelDoc2 doc) { var errors = 0; sw.ActivateDoc3(doc.GetTitle(), false, 0, ref errors); }

    public static void Note(string log, string text)
    {
        for (var attempt = 0; ; attempt++)
        {
            try { File.AppendAllText(log, DateTime.UtcNow.Ticks + "|" + text + System.Environment.NewLine); return; }
            catch (IOException) { if (attempt > 50) throw; Thread.Sleep(10); }
        }
    }

    // Subscribes one event whatever its signature, so that a wrong guess of a signature cannot make a notice look absent.
    static void Hook(object source, Type events, string name, string log, string document)
    {
        var info = events.GetEvent(name);
        if (info == null) throw new InvalidOperationException(events.Name + " has no event " + name + ".");
        var invoke = info.EventHandlerType.GetMethod("Invoke");
        var parameters = invoke.GetParameters().Select(p => Expression.Parameter(p.ParameterType, p.Name)).ToArray();
        Expression note = Expression.Call(typeof(Client).GetMethod("Note"), Expression.Constant(log), Expression.Constant(document + " " + name));
        var body = invoke.ReturnType == typeof(void) ? note : Expression.Block(note, Expression.Default(invoke.ReturnType));
        info.AddEventHandler(source, Expression.Lambda(info.EventHandlerType, body, parameters).Compile());
    }

    static readonly string[] Events =
    {
        "ModifyNotify", "RenameItemNotify", "AddCustomPropertyNotify", "ChangeCustomPropertyNotify", "DimensionChangeNotify",
        "RegenPostNotify2", "UserSelectionPostNotify", "NewSelectionNotify", "FileSaveNotify", "FileSavePostNotify", "DestroyNotify2",
    };

    // The watched objects, kept for as long as the watch lasts: a wrapper nothing refers to is collected, and its subscriptions
    // end without a word, which would read as notices SolidWorks did not raise.
    static readonly List<object> Kept = new List<object>();

    // Watches the part and the assembly until the stop file appears, pumping messages so that SolidWorks' calls arrive.
    static void Observe(ISldWorks sw, string part, string assembly, string folder)
    {
        var log = Path.Combine(folder, "notices.log");
        object partDoc = (PartDoc)Doc(sw, part);
        object assemblyDoc = (AssemblyDoc)Doc(sw, assembly);
        Kept.Add(sw);
        Kept.Add(partDoc);
        Kept.Add(assemblyDoc);
        foreach (var name in Events)
        {
            Hook((DPartDocEvents_Event)partDoc, typeof(DPartDocEvents_Event), name, log, "part");
            Hook((DAssemblyDocEvents_Event)assemblyDoc, typeof(DAssemblyDocEvents_Event), name, log, "assembly");
        }
        Hook((DSldWorksEvents_Event)sw, typeof(DSldWorksEvents_Event), "ActiveDocChangeNotify", log, "application");
        File.WriteAllText(Path.Combine(folder, "ready"), "ready");
        var until = DateTime.UtcNow.AddMinutes(5);
        while (!File.Exists(Path.Combine(folder, "stop")) && DateTime.UtcNow < until) { Application.DoEvents(); Thread.Sleep(20); }
    }

    static void Step(string log, string name, Action change)
    {
        Note(log, "step " + name);
        change();
        Thread.Sleep(1500);
    }

    // The changes: a feature renamed, its dimension changed and rebuilt, a property added, a selection, a save.
    static void Edit(ISldWorks sw, string path, string feature, string newName, string log)
    {
        var doc = Doc(sw, path);
        var prefix = path.EndsWith(".SLDASM", StringComparison.OrdinalIgnoreCase) ? "assembly " : "part ";
        Activate(sw, doc);
        Thread.Sleep(1000);
        Step(log, prefix + "rename", delegate
        {
            var found = path.EndsWith(".SLDASM", StringComparison.OrdinalIgnoreCase)
                ? (Feature)((AssemblyDoc)doc).FeatureByName(feature) : (Feature)((PartDoc)doc).FeatureByName(feature);
            found.Name = newName;
            if (found.Name != newName) throw new InvalidOperationException("Not renamed.");
        });
        Step(log, prefix + "dimension", delegate
        {
            var dimension = (Dimension)doc.Parameter("D1@" + newName);
            var target = dimension.SystemValue + 0.03;
            dimension.SystemValue = target;
            doc.EditRebuild3();
            if (Math.Abs(dimension.SystemValue - target) > 1e-9) throw new InvalidOperationException("The dimension did not change.");
        });
        Step(log, prefix + "property", delegate { doc.Extension.get_CustomPropertyManager("").Add3("client", 30, "yes", 1); });
        Step(log, prefix + "select", delegate
        {
            if (!doc.Extension.SelectByID2("Front Plane", "PLANE", 0, 0, 0, false, 0, null, 0)) throw new InvalidOperationException("Nothing selected.");
            doc.ClearSelection2(true);
        });
        Step(log, prefix + "save", delegate
        {
            int errors = 0, warnings = 0;
            if (!doc.Save3(1, ref errors, ref warnings)) throw new InvalidOperationException("Not saved: " + errors);
        });
    }

    public static string Run(int pid, string action, string a, string b, string c)
    {
        var sw = Attach(pid);
        if (action == "observe") { Observe(sw, a, b, c); return "done"; }
        if (action == "edit")
        {
            var parts = a.Split('|');
            // The assembly first and the part last: the part is then on screen with no activation after its change.
            Edit(sw, parts[1], "Plane1", "Datum", b);
            Edit(sw, parts[0], "Boss-Extrude1", "Renamed", b);
            return "done";
        }
        if (action == "close")
        {
            foreach (var path in a.Split('|').Reverse())
            {
                var title = Doc(sw, path).GetTitle();
                Step(b, (path.EndsWith(".SLDASM", StringComparison.OrdinalIgnoreCase) ? "assembly " : "part ") + "close", delegate { sw.CloseDoc(title); });
            }
            return "done";
        }
        if (action == "state")
        {
            int command; string title; bool ui;
            sw.GetRunningCommandInfo(out command, out title, out ui);
            var active = (ModelDoc2)sw.ActiveDoc;
            var sketch = active != null && active.GetActiveSketch2() != null;
            return "command=" + (command != (int)swCommands_e.swCommands_NoCommand) + " sketch=" + sketch;
        }
        if (action == "command") return "ran=" + sw.RunCommand((int)swCommands_e.swCommands_Fillet, "");
        if (action == "cancel") return "ran=" + sw.RunCommand((int)swCommands_e.swCommands_PmCancel, "");
        if (action == "dialog") { sw.SendMsgToUser2("reads default check", 2, 2); return "answered"; }
        var model = Doc(sw, a);
        Activate(sw, model);
        if (action == "sketch")
        {
            if (!model.Extension.SelectByID2("Front Plane", "PLANE", 0, 0, 0, false, 0, null, 0)) throw new InvalidOperationException("No plane.");
            model.SketchManager.InsertSketch(true);
        }
        else if (action == "unsketch") { model.SketchManager.InsertSketch(true); model.ClearSelection2(true); }
        else if (action == "view") { model.ShowNamedView2("*Isometric", 7); model.ViewZoomtofit2(); }
        else if (action == "redraw") { model.FeatureManager.UpdateFeatureTree(); model.GraphicsRedraw2(); Thread.Sleep(1000); }
        else if (action != "activate") throw new ArgumentException("Unknown action " + action);
        return "done";
    }
}
