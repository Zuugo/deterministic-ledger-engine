using System.Security.Cryptography;
using Ledger.Application.Ports;
using Ledger.Infrastructure.Votes;

namespace Ledger.Infrastructure.Tests;

public class FileVoteStoreTests : IDisposable
{
    private readonly TempDirectory _temp = new();

    private string VotePath => Path.Combine(_temp.Path, FileVoteStore.FileName);

    [Fact]
    public void A_new_replica_starts_with_no_term_and_no_vote()
    {
        var store = new FileVoteStore(_temp.Path);

        Assert.Equal(SavedVote.None, store.Load());
        Assert.False(File.Exists(VotePath));
    }

    [Fact]
    public void A_saved_vote_survives_a_restart()
    {
        new FileVoteStore(_temp.Path).Save(new SavedVote(5, 2));

        Assert.Equal(new SavedVote(5, 2), new FileVoteStore(_temp.Path).Load());
    }

    [Fact]
    public void The_term_never_goes_back()
    {
        var store = new FileVoteStore(_temp.Path);
        store.Save(new SavedVote(5, null));

        Assert.Throws<InvalidOperationException>(() => store.Save(new SavedVote(4, null)));
        Assert.Equal(new SavedVote(5, null), new FileVoteStore(_temp.Path).Load());
    }

    [Fact]
    public void A_vote_cannot_change_within_a_term()
    {
        var store = new FileVoteStore(_temp.Path);
        store.Save(new SavedVote(5, null));
        store.Save(new SavedVote(5, 2));
        store.Save(new SavedVote(5, 2));

        Assert.Throws<InvalidOperationException>(() => store.Save(new SavedVote(5, 3)));
        Assert.Throws<InvalidOperationException>(() => store.Save(new SavedVote(5, null)));

        store.Save(new SavedVote(6, 3));
        Assert.Equal(new SavedVote(6, 3), new FileVoteStore(_temp.Path).Load());
    }

    [Fact]
    public void A_restarted_replica_still_refuses_a_second_vote_in_the_same_term()
    {
        new FileVoteStore(_temp.Path).Save(new SavedVote(5, 2));
        var restarted = new FileVoteStore(_temp.Path);

        Assert.Throws<InvalidOperationException>(() => restarted.Save(new SavedVote(5, 3)));
    }

    [Fact]
    public void A_damaged_vote_file_stops_the_replica_from_starting()
    {
        new FileVoteStore(_temp.Path).Save(new SavedVote(5, 2));
        var bytes = File.ReadAllBytes(VotePath);
        bytes[6] ^= 0xFF;
        File.WriteAllBytes(VotePath, bytes);

        Assert.Throws<VoteFileCorruptedException>(() => new FileVoteStore(_temp.Path));
    }

    [Fact]
    public void A_vote_file_from_a_newer_build_is_refused()
    {
        new FileVoteStore(_temp.Path).Save(new SavedVote(5, 2));
        var bytes = File.ReadAllBytes(VotePath);
        bytes[4] = 9;
        SHA256.HashData(bytes.AsSpan(0, 18), bytes.AsSpan(18));
        File.WriteAllBytes(VotePath, bytes);

        var error = Assert.Throws<VoteFileCorruptedException>(() => new FileVoteStore(_temp.Path));
        Assert.Contains("format 9", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void An_unfinished_save_is_thrown_away_and_the_old_vote_stands()
    {
        new FileVoteStore(_temp.Path).Save(new SavedVote(5, 2));
        File.WriteAllBytes(Path.Combine(_temp.Path, "vote.tmp"), [1, 2, 3]);

        var store = new FileVoteStore(_temp.Path);

        Assert.Equal(new SavedVote(5, 2), store.Load());
        Assert.False(File.Exists(Path.Combine(_temp.Path, "vote.tmp")));
    }

    public void Dispose() => _temp.Dispose();
}
