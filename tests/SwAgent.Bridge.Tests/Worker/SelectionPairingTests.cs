using SwAgent.Bridge.Worker;
using Xunit;

namespace SwAgent.Bridge.Tests.Worker;

/// <summary>selectionResult answers paired with selections by seq, never by order (SPEC/02 §4.1; B3 review, verification finding 1).</summary>
public sealed class SelectionPairingTests
{
    private static SelectionPairing Sent(params long[] seqs)
    {
        var pairing = new SelectionPairing();
        foreach (var seq in seqs)
            pairing.Sent(seq);
        return pairing;
    }

    [Fact]
    public void A_refusal_that_arrives_before_older_answers_closes_only_its_own_seq()
    {
        var pairing = Sent(7, 8, 9);

        var refused = pairing.Answer(9, applied: false)!;
        Assert.True(refused.Closes(9));
        Assert.False(refused.Closes(7)); // still on its way: its own answer counts
        Assert.False(refused.Closes(8));

        var seven = pairing.Answer(7, applied: true)!;
        Assert.True(seven.Closes(7));
        Assert.False(seven.Closes(8));
        var eight = pairing.Answer(8, applied: true)!;
        Assert.True(eight.Closes(8));
        Assert.True(pairing.IsEmpty);
    }

    [Fact]
    public void An_applied_answer_closes_older_seqs_whose_answer_went_missing()
    {
        var pairing = Sent(3, 4);
        var four = pairing.Answer(4, applied: true)!;
        Assert.True(four.Closes(3));
        Assert.True(four.Closes(4));
        Assert.Null(pairing.Answer(3, applied: true)); // late: a stray now
    }

    [Fact]
    public void A_choice_refused_as_replaced_is_answered_by_the_newer_one()
    {
        var pairing = Sent(5, 6);
        var replaced = pairing.Answer(5, applied: false)!;
        Assert.False(replaced.Closes(5)); // the newer selection is on its way
        var six = pairing.Answer(6, applied: true)!;
        Assert.True(six.Closes(5));
        Assert.True(six.Closes(6));
    }

    [Fact]
    public void A_refusal_of_the_newest_also_answers_versions_never_sent()
    {
        var pairing = Sent(10);
        var refused = pairing.Answer(10, applied: false)!;
        Assert.True(refused.Closes(9)); // a change that a newer one superseded before it was sent
        Assert.True(refused.Closes(10));
        Assert.False(refused.Closes(11));
    }

    [Fact]
    public void An_answer_nobody_waits_for_is_a_stray()
    {
        var pairing = Sent(2);
        Assert.Null(pairing.Answer(0, applied: true));
        Assert.Null(pairing.Answer(3, applied: false));
        pairing.Clear();
        Assert.Null(pairing.Answer(2, applied: true));
    }
}
