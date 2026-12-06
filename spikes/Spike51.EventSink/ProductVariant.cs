using SolidWorks.Interop.sldworks;
using SwAgent.Host.Interop;

namespace SwAgent.Spikes.Spike51;

/// <summary>The product's SolidWorksEvents (linked from src/SwAgent.Host/Interop), subscribed the way
/// ReadSessionNotices.Track subscribes a document: every event name, one handler each.</summary>
public static class ProductVariant
{
    public static Subscription Subscribe(ModelDoc2 doc, Tally tally)
    {
        var itf = SolidWorksEvents.DocumentInterface(doc) ?? throw new ArgumentException("Not a part, assembly or drawing.");
        var handlers = DocEvents.Names(doc).Select(name => (name, Counter(itf, name, tally))).ToList();
        var subscription = SolidWorksEvents.Subscribe(doc, itf, handlers);
        return new("product", SolidWorksEvents.ConnectionCount, subscription.Dispose);
    }

    /// <summary>A Func of the event's signature that counts the call.</summary>
    private static Delegate Counter(Type itf, string name, Tally tally)
    {
        var method = itf.GetMethod(name)!;
        var types = method.GetParameters().Select(p => p.ParameterType).Append(typeof(int)).ToArray();
        var funcType = System.Linq.Expressions.Expression.GetFuncType(types);
        var parameters = method.GetParameters().Select(p => System.Linq.Expressions.Expression.Parameter(p.ParameterType, p.Name)).ToArray();
        var call = System.Linq.Expressions.Expression.Call(System.Linq.Expressions.Expression.Constant(tally),
            typeof(Tally).GetMethod(nameof(Tally.Hit))!, System.Linq.Expressions.Expression.Constant(name));
        return System.Linq.Expressions.Expression.Lambda(funcType, call, parameters).Compile();
    }
}
