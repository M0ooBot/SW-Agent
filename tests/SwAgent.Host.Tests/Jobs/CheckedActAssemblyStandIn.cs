using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SwAgent.Host.Tests.Support;

namespace SwAgent.Host.Tests.Jobs;

public sealed partial class CheckedActRecheckTests
{
    public interface IAssemblyModel : ModelDoc2, AssemblyDoc;

    /// <summary>One resolved component of an assembly, where a test put it.</summary>
    internal sealed class AssemblyComponent
    {
        internal AssemblyComponent(Part part)
        {
            Part = part;
            Model = StandIn.Create<Component2>(("GetSuppression2", _ => (int)swComponentSuppressionState_e.swComponentResolved),
                ("get_Transform2", _ => StandIn.Create<MathTransform>(("get_ArrayData",
                    _ => new double[] { 1, 0, 0, 0, 1, 0, 0, 0, 1, X, 0, 0, 1, 0, 0, 0 }))),
                ("GetModelDoc2", _ => Part.Model), ("GetPathName", _ => Part.Path), ("get_IsVirtual", _ => false),
                ("get_ReferencedConfiguration", _ => "Default"), ("IsFixed", _ => false), ("get_Name2", _ => "component-1"));
        }

        internal Part Part { get; }
        internal Component2 Model { get; }
        internal double X { get; set; }
    }

    /// <summary>An untitled, visible assembly, which a test can read, copy and change.</summary>
    internal sealed class Assembly
    {
        internal Assembly(List<AssemblyComponent>? components = null)
        {
            Components = components ?? [];
            var manager = StandIn.Create<CustomPropertyManager>(("GetNames", _ => Properties),
                ("get_Count", _ => Properties.Length),
                ("Get6", args =>
                {
                    args[2] = args[3] = "value";
                    args[4] = args[5] = false;
                    return (int)swCustomInfoGetResult_e.swCustomInfoGetResult_ResolvedValue;
                }),
                ("GetType2", _ => (int)swCustomInfoType_e.swCustomInfoText));
            var extension = StandIn.Create<ModelDocExtension>(
                ("get_CustomPropertyManager", _ => manager),
                ("GetDependencies", _ => null), ("GetModelViewCount", _ => 1), ("HasDesignTable", _ => false),
                ("GetPersistReference3", args => new byte[] { 1, (byte)Components.FindIndex(item => ReferenceEquals(item.Model, args[0])) }),
                ("GetObjectByPersistReference3", args =>
                {
                    args[1] = 0;
                    return Components[((byte[])args[0]!)[1]].Model;
                }),
                ("SaveAs3", args =>
                {
                    // As SolidWorks does on the first save-copy of a freshly opened assembly.
                    if (FreshlyOpened)
                    {
                        FreshlyOpened = false;
                        Stamp++;
                        Dirty = true;
                    }
                    Saving?.Invoke();
                    File.WriteAllText((string)args[0]!, "native assembly copy");
                    return true;
                }));
            var configuration = StandIn.Create<Configuration>(("get_Name", _ => "Default"));
            var configurations = StandIn.Create<ConfigurationManager>(("get_ActiveConfiguration", _ => configuration));
            var equations = StandIn.Create<EquationMgr>(("GetCount", _ => 0), ("GetDisabledEquationCount", _ => 0),
                ("get_AutomaticRebuild", _ => true), ("get_AutomaticSolveOrder", _ => true),
                ("get_AngularEquationUnits", _ => 0), ("get_FilePath", _ => ""), ("get_LinkToFile", _ => false));
            Model = StandIn.Create<IAssemblyModel>(
                ("GetType", _ => (int)swDocumentTypes_e.swDocASSEMBLY),
                ("GetUpdateStamp", _ => Stamp), ("GetSaveFlag", _ => Dirty),
                ("GetPathName", _ => ""), ("GetTitle", _ => "Assem1"), ("get_Visible", _ => true),
                ("IsOpenedReadOnly", _ => false), ("GetActiveSketch2", _ => null), ("IsEditingSelf", _ => true),
                ("get_ConfigurationManager", _ => configurations), ("GetActiveConfiguration", _ => configuration),
                ("GetConfigurationNames", _ => Configurations), ("GetConfigurationCount", _ => Configurations.Length),
                ("get_Extension", _ => extension), ("FirstFeature", _ => null),
                ("GetLightSourceCount", _ =>
                {
                    // Only a full structure read asks for the lights.
                    SnapshotReads++;
                    return 0;
                }), ("GetEquationMgr", _ => equations),
                ("GetLightWeightComponentCount", _ => 0), ("GetComponentCount", _ => Components.Count),
                ("GetComponents", _ => Components.Select(item => (object)item.Model).ToArray()),
                ("get_SelectionManager", _ => StandIn.Create<SelectionMgr>(("GetSelectedObjectCount2", _ => 0))));
        }

        internal IAssemblyModel Model { get; }
        internal List<AssemblyComponent> Components { get; }
        /// <summary>What happens during a save-copy.</summary>
        internal Action? Saving { get; set; }
        /// <summary>The assembly a reopened copy shows: the same components.</summary>
        internal Assembly Copy() => new(Components);
        /// <summary>Its next save-copy moves the update stamp by one and turns the save flag on.</summary>
        internal bool FreshlyOpened { get; set; }
        internal int Stamp { get; set; } = 30;
        internal bool Dirty { get; set; }
        internal string[] Properties { get; set; } = [];
        internal string[] Configurations { get; set; } = ["Default"];

        /// <summary>How often the assembly structure was read.</summary>
        internal int SnapshotReads { get; set; }
    }
}
