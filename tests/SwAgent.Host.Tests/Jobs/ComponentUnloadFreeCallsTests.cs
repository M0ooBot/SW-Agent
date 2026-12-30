using SwAgent.Host.Jobs;
using Xunit;

namespace SwAgent.Host.Tests.Jobs;

public sealed class ComponentUnloadFreeCallsTests
{
    [Theory]
    [InlineData("var a = (AssemblyDoc)ctx.Document; var d = a.CreateMateData(5); a.CreateMate(d); ctx.Document.EditRebuild3();")]
    [InlineData("((Dimension)ctx.Document.Parameter(\"D1@Distance1\")).SystemValue = 0.01;")]
    [InlineData("var c = ((object[])((AssemblyDoc)ctx.Document).GetComponents(true)).Cast<Component2>().First(); c.Transform2 = c.Transform2;")]
    [InlineData("double Twice(double x) => x * 2; ctx.SetResult(Twice((double)swMateType_e.swMateDISTANCE));")]
    [InlineData("var n = ctx.Params.GetNumber(\"d\"); if (ctx.Document is null) throw new InvalidOperationException(\"none\");")]
    public void A_snippet_of_listed_calls_cannot_unload(string code) => Assert.True(ComponentUnloadFreeCalls.Only(code));

    [Theory]
    [InlineData("component.SetSuppression2(0);")]
    [InlineData("ctx.Document.Extension.DeleteSelection2(0);")]
    [InlineData("assembly.ReplaceComponents2(path, \"\", true, 0, true);")]
    [InlineData("thing.SomethingNobodyListed();")]
    [InlineData("component.ReferencedConfiguration = \"Other\";")]
    [InlineData("dynamic d = ctx.Document; d.Name2 = 1;")]
    [InlineData("ctx.Document.GetType().InvokeMember(\"EditDelete\", 0, null, ctx.Document, null);")]
    [InlineData("System.Action act = null; act();")]
    [InlineData("var x = new Something();")]
    [InlineData("var f = component.SetSuppression2; f(0);")]
    [InlineData("var q = from c in parts select c;")]
    // A property pattern reads a member without naming it in a member access.
    [InlineData("if (ctx.Sw is { ActiveDoc: ModelDoc2 d }) ctx.SetResult(1);")]
    // A variable named like a constants type, or a member of one that is called or assigned.
    [InlineData("var swc_e = component; swc_e.SetSuppression2(0);")]
    [InlineData("var swc_e = component; var f = swc_e.SetSuppression2;")]
    [InlineData("swThing_e.SetSuppression2(0);")]
    [InlineData("swThing_e.ReferencedConfiguration = \"Other\";")]
    [InlineData("[System.Runtime.InteropServices.DllImport(\"x\")] static extern void Run(); Run();")]
    [InlineData("ctx.Document.ForceRebuild3(false);")]
    [InlineData("this is not C#")]
    [InlineData("")]
    public void Anything_else_may_unload(string code) => Assert.False(ComponentUnloadFreeCalls.Only(code));

    [Fact]
    public void Every_entry_says_why() => Assert.All(ComponentUnloadFreeCalls.Members, item => Assert.NotEmpty(item.Value));
}
