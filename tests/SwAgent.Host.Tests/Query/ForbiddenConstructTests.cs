using Xunit;
using static SwAgent.Host.Tests.Query.Queries;

namespace SwAgent.Host.Tests.Query;

/// <summary>Every construct SPEC/01 §8.2 rejects before the allowlist walk is rejected, by name.</summary>
public sealed class ForbiddenConstructTests
{
    [Theory]
    [InlineData("extern", "static extern int GetTickCount();\nreturn 0;")]
    [InlineData("attribute", "[System.Obsolete] int F() => 1;\nreturn F();")]
    [InlineData("attribute", "Func<int> f = [System.Obsolete] () => 1;\nreturn f();")]
    [InlineData("attribute", "int F([System.Diagnostics.CodeAnalysis.NotNull] string s) => 1;\nreturn F(\"a\");")]
    [InlineData("unsafe", "unsafe { }\nreturn 0;")]
    [InlineData("unsafe", "unsafe int F() => 1;\nreturn F();")]
    [InlineData("fixed", "fixed (char* p = \"x\") { }\nreturn 0;")]
    [InlineData("stackalloc", "Span<int> s = stackalloc int[4];\nreturn s.Length;")]
    [InlineData("function pointer", "delegate*<int> p = null;\nreturn 0;")]
    [InlineData("__arglist", "int F(__arglist) => 0;\nreturn F(__arglist(1));")]
    [InlineData("__makeref", "int x = 1;\nvar r = __makeref(x);\nreturn 0;")]
    [InlineData("__reftype", "int x = 1;\nvar r = __makeref(x);\nreturn __reftype(r);")]
    [InlineData("__refvalue", "int x = 1;\nvar r = __makeref(x);\nreturn __refvalue(r, int);")]
    [InlineData("dynamic", "dynamic d = 1;\nreturn d;")]
    [InlineData("dynamic", "var list = new List<dynamic>();\nreturn list;")]
    [InlineData("typeof", "typeof(string)")]
    [InlineData("typeof", "typeof(System.IO.File).Name")]
    [InlineData("nameof", "nameof(System.IO.File)")]
    [InlineData("nameof", "nameof(Read.OpenDocuments)")]
    [InlineData("nameof", "nameof(DocInfo.Path)")]
    [InlineData("System.Linq.Expressions", "System.Linq.Expressions.Expression<Func<int>> e = () => 1;\nreturn e;")]
    [InlineData("System.Linq.Expressions", "System.Linq.Expressions.Expression.Constant(1)")]
    [InlineData("async", "Func<System.Threading.Tasks.Task<int>> f = async () => 1;\nreturn 0;")]
    [InlineData("await", "Func<System.Threading.Tasks.Task<int>> f = null!;\nf = async () => await f();\nreturn 0;")]
    [InlineData("lock", "var gate = \"g\";\nlock (gate) { }\nreturn 0;")]
    [InlineData("new T()", "T Make<T>() where T : new() => new T();\nreturn Make<List<int>>();")]
    public void Construct_is_rejected_by_name(string name, string code)
    {
        Assert.Contains(name, RejectedNames(code));
    }

    [Fact]
    public void An_extern_local_function_with_DllImport_is_rejected_for_both()
    {
        var names = RejectedNames("""
            [System.Runtime.InteropServices.DllImport("kernel32")]
            static extern uint GetTickCount();
            return GetTickCount();
            """);
        Assert.Contains("attribute", names);
        Assert.Contains("extern", names);
    }

    [Fact]
    public void Every_rejected_construct_is_listed_with_its_line()
    {
        var error = AssertFails("""
            var t = typeof(string);
            dynamic d = 1;
            Span<int> s = stackalloc int[1];
            return nameof(System.IO.File);
            """, Core.Errors.ErrorCode.RejectedSymbol);
        Assert.Equal(
            [("typeof", 1), ("dynamic", 2), ("stackalloc", 3), ("nameof", 4)],
            error.Problems.Select(p => (p.Name, p.Line ?? 0)).ToList());
        Assert.Contains("line 1, column 9: `typeof` is not allowed in a query", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Constructs_are_reported_before_compile_errors()
    {
        // The undefined name is a compile error; the typeof is still what the agent hears first.
        Assert.Contains("typeof", RejectedNames("return (typeof(string), undefinedName);"));
    }

    [Theory]
    [InlineData("var x = 1;\nreturn nameof(x);", "x")]
    [InlineData("int Twice(int n) => n * 2;\nreturn nameof(Twice);", "Twice")]
    [InlineData("Func<int, string> f = n => nameof(n);\nreturn f(1);", "n")]
    public void Nameof_on_the_querys_own_locals_is_allowed(string code, string expected)
    {
        Assert.Equal(expected, Run(code));
    }

    [Fact]
    public void Nameof_on_a_range_variable_is_allowed()
    {
        AssertCompiles("from d in OpenDocuments() select nameof(d)");
    }

    [Fact]
    public void A_local_named_dynamic_is_not_the_dynamic_type()
    {
        Assert.Equal("1", Run("var dynamic = 1;\nreturn dynamic;"));
    }
}
