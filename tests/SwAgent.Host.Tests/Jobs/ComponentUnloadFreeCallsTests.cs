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
    [InlineData("this is not C#")]
    [InlineData("")]
    public void Anything_else_may_unload(string code) => Assert.False(ComponentUnloadFreeCalls.Only(code));

    [Fact]
    public void Every_entry_says_why() => Assert.All(ComponentUnloadFreeCalls.Members, item => Assert.NotEmpty(item.Value));
}
