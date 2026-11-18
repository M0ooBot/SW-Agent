using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace SwAgent.Host.Query;

/// <summary>
/// Estimates, from the syntax alone and before Roslyn binds anything, the longest constant
/// string a query can make (<see cref="QueryLimits.MaxStringConstantLength"/>). Roslyn folds
/// constant expressions while it binds, so <c>const string c1 = c0 + c0; const string c2 = c1 + c1; …</c>
/// costs memory, and image size, exponential in the number of steps. The estimate never falls
/// short: a string literal counts its length, a name of a constant local the longest of the
/// initializers declared under that name, <c>+</c> and an interpolated string the sum of their
/// parts (only they build strings), anything else the longest of what it contains. Each node
/// and each constant is estimated once, so the cost is linear in the code.
/// </summary>
internal static class ConstantStrings
{
    /// <summary>The longest estimate over every expression in the code, saturating just past <paramref name="limit"/>.</summary>
    /// <param name="root">The parsed code.</param>
    /// <param name="limit">The limit.</param>
    /// <returns>The estimate, at most <paramref name="limit"/> + 1.</returns>
    internal static long LongestEstimate(SyntaxNode root, long limit)
    {
        var estimator = new Estimator(root, limit + 1);
        long longest = 0;
        foreach (var expression in root.DescendantNodesAndSelf().OfType<ExpressionSyntax>())
        {
            longest = Math.Max(longest, estimator.Of(expression));
            if (longest > limit)
                break;
        }
        return longest;
    }

    private sealed class Estimator
    {
        private readonly Dictionary<string, List<ExpressionSyntax>> _constants = new(StringComparer.Ordinal);
        private readonly Dictionary<string, long> _byName = new(StringComparer.Ordinal);
        private readonly HashSet<string> _inProgress = new(StringComparer.Ordinal);
        private readonly Dictionary<SyntaxNode, long> _byNode = [];
        private readonly long _cap;

        internal Estimator(SyntaxNode root, long cap)
        {
            _cap = cap;
            foreach (var declaration in root.DescendantNodesAndSelf().OfType<LocalDeclarationStatementSyntax>())
            {
                if (!declaration.IsConst)
                    continue;
                foreach (var declarator in declaration.Declaration.Variables)
                {
                    if (declarator.Initializer is not { Value: { } value })
                        continue;
                    var name = declarator.Identifier.ValueText;
                    if (!_constants.TryGetValue(name, out var values))
                        _constants[name] = values = [];
                    values.Add(value);
                }
            }
        }

        /// <summary>The estimate for one expression (memoised).</summary>
        internal long Of(ExpressionSyntax expression)
        {
            if (_byNode.TryGetValue(expression, out var known))
                return known;
            var estimate = Math.Min(Compute(expression), _cap);
            _byNode[expression] = estimate;
            return estimate;
        }

        private long Compute(ExpressionSyntax expression) => expression switch
        {
            LiteralExpressionSyntax literal => literal.Token.ValueText.Length,
            IdentifierNameSyntax name => Constant(name.Identifier.ValueText),
            BinaryExpressionSyntax { RawKind: (int)SyntaxKind.AddExpression } add => Add(Of(add.Left), Of(add.Right)),
            InterpolatedStringExpressionSyntax interpolated => interpolated.Contents.Aggregate(0L, (sum, part) => Add(sum, part switch
            {
                InterpolatedStringTextSyntax text => text.TextToken.ValueText.Length,
                InterpolationSyntax hole => Of(hole.Expression),
                _ => part.Span.Length,
            })),
            _ => expression.DescendantNodes(n => n == expression || n is not ExpressionSyntax)
                .OfType<ExpressionSyntax>()
                .Aggregate(0L, (longest, inner) => Math.Max(longest, Of(inner))),
        };

        /// <summary>The longest initializer declared for a constant local of this name; 0 for any other name.</summary>
        private long Constant(string name)
        {
            if (_byName.TryGetValue(name, out var known))
                return known;
            if (!_constants.TryGetValue(name, out var values) || !_inProgress.Add(name))
                return 0; // not a constant local, or a cycle (a compile error)
            var estimate = values.Aggregate(0L, (longest, value) => Math.Max(longest, Of(value)));
            _inProgress.Remove(name);
            _byName[name] = estimate;
            return estimate;
        }

        private long Add(long a, long b) => Math.Min(_cap, a + b);
    }
}
