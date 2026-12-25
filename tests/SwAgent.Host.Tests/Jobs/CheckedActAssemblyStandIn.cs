using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SwAgent.Host.Tests.Support;

namespace SwAgent.Host.Tests.Jobs;

public sealed partial class CheckedActRecheckTests
{
    public interface IAssemblyModel : ModelDoc2, AssemblyDoc;

    /// <summary>An untitled, visible assembly with no components, which a test can read, copy and change.</summary>
    internal sealed class Assembly
    {
        internal Assembly()
        {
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
                ("SaveAs3", args =>
                {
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
                ("GetUpdateStamp", _ => 30), ("GetSaveFlag", _ => false),
                ("GetPathName", _ => ""), ("GetTitle", _ => "Assem1"), ("get_Visible", _ => true),
                ("IsOpenedReadOnly", _ => false),
                ("get_ConfigurationManager", _ => configurations), ("GetActiveConfiguration", _ => configuration),
                ("GetConfigurationNames", _ => Configurations), ("GetConfigurationCount", _ => Configurations.Length),
                ("get_Extension", _ => extension), ("FirstFeature", _ => null),
                ("GetLightSourceCount", _ => 0), ("GetEquationMgr", _ => equations),
                ("GetLightWeightComponentCount", _ => 0), ("GetComponentCount", _ => 0),
                ("GetComponents", _ =>
                {
                    SnapshotReads++;
                    return Array.Empty<object>();
                }),
                ("get_SelectionManager", _ => StandIn.Create<SelectionMgr>(("GetSelectedObjectCount2", _ => 0))));
        }

        internal IAssemblyModel Model { get; }
        internal string[] Properties { get; set; } = [];
        internal string[] Configurations { get; set; } = ["Default"];

        /// <summary>How often the assembly structure was read.</summary>
        internal int SnapshotReads { get; set; }
    }
}
