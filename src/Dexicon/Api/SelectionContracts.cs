using System.Text.Json.Serialization;
using Dexicon.Core.Auth;
using Dexicon.Core.Catalog;
using Dexicon.Core.Documents;
using Dexicon.Core.Indexing;
using Dexicon.Core.Selection;
using Microsoft.EntityFrameworkCore;

namespace Dexicon.Api;

/// <param name="Inputs">Names or ids of the corpora to choose documents from.</param>
/// <param name="Criteria">The topic: what the documents should be about, in words. Orders the documents for a reviewer and suggests ones no rule matches. Left out, the saved text stays.</param>
/// <param name="Rules">
/// In order: the first that matches a document decides. An input is named as in <paramref name="Inputs"/>. Left out, the
/// saved rules stay. An empty list removes them.
/// </param>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record SelectionRequest(
    IReadOnlyList<string>? Inputs, string? Criteria = null, IReadOnlyList<SelectionRule>? Rules = null);

/// <summary>How many documents stand at each verdict. <c>Undecided</c> ones have no verdict: no refresh has reached them, or their text could not be read.</summary>
public sealed record SelectionCounts(int Include, int Exclude, int Review, int NeedsPerson, int Undecided);

/// <param name="Changed">Documents whose file is different from the one a person decided on.</param>
/// <param name="ToAdd">Included documents that no refresh has reached yet. One with no text, or that failed, is not counted.</param>
/// <param name="ToRemove">Documents still in the index that are no longer included. The next refresh removes them.</param>
/// <param name="ByRule">How many documents match each rule, in the order of the rules, whatever a person decided on them since.</param>
/// <param name="NoRule">How many documents match no rule.</param>
/// <param name="Suggested">How many documents that match no rule, and that no person decided on, are among the closest in meaning to the topic.</param>
/// <param name="Compared">Whether the documents have been compared with the topic, which gives the list its order.</param>
public sealed record SelectionView(
    IReadOnlyList<string> Inputs, string Criteria, IReadOnlyList<SelectionRule> Rules,
    SelectionCounts Counts, int Changed, int ToAdd, int ToRemove,
    IReadOnlyList<int> ByRule, int NoRule, int Suggested, bool Compared);

/// <param name="Verdict">Null when nothing has been decided yet.</param>
/// <param name="Method">Who or what gave the verdict: "rule" or "person".</param>
/// <param name="Rule">
/// The rule that matches the document, counted from 1, whoever gave the verdict. Null when none does, or when the rules
/// were changed and no refresh has run them yet.
/// </param>
/// <param name="MatchesNoRule">The current rules have run on it and none matched.</param>
/// <param name="Changed">The file is different from the one this verdict was given for.</param>
/// <param name="IndexStatus">What the last refresh made of the file. Null when it has not been indexed.</param>
/// <param name="ReadFrom">Where the text of the document can be read: a corpus and the path the document has in it.</param>
public sealed record SelectionDocument(
    string Path, string Title, IReadOnlyList<string> Inputs, long SizeBytes,
    Verdict? Verdict, string? Method, string? ActorName, string? Reason, DateTime? DecidedUtc,
    int? Rule, bool MatchesNoRule, bool Changed, FileStatus? IndexStatus, SelectionReadFrom ReadFrom);

public sealed record SelectionReadFrom(string Corpus, string Path);

public sealed record SelectionDocumentPage(int Total, IReadOnlyList<SelectionDocument> Documents);

/// <param name="Verdict">Null when the entry withdrew an earlier verdict.</param>
/// <param name="Rule">For a verdict of the rules, the one that matched, counted from 1 in the rules of that time. Null when none did.</param>
public sealed record SelectionHistoryEntry(
    Verdict? Verdict, string Method, int? Rule, string? ActorName, string? Reason, DateTime DecidedUtc);

/// <param name="Paths">Documents by workspace path, as the document list returns them.</param>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record SelectionExcerptRequest(IReadOnlyList<string>? Paths);

/// <param name="Excerpt">Null when the text of the document could not be read.</param>
public sealed record SelectionExcerpt(string Path, Excerpt? Excerpt);

/// <param name="Paths">Documents by workspace path, as the document list returns them.</param>
/// <param name="Withdraw">Takes back the verdict given before, so the rules decide again. Sent in place of a verdict.</param>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record SelectionDecisionRequest(
    IReadOnlyList<string>? Paths, Verdict? Verdict = null, bool Withdraw = false, string? Reason = null);

/// <param name="Rules">What each rule decides, in the order of the rules.</param>
/// <param name="NoRule">The documents that match no rule and are left out.</param>
/// <param name="Unread">How many could not be decided, because a rule needs their text and it could not be read.</param>
/// <param name="Topic">What the topic would do. Null when there is none, or when the corpus has never been saved with corpora to choose from.</param>
public sealed record SelectionPreview(
    int Documents, IReadOnlyList<SelectionPreviewGroup> Rules, SelectionPreviewGroup NoRule, int Unread,
    SelectionTopicPreview? Topic);

/// <param name="Available">False when the embedding model did not answer. The rest is empty then.</param>
/// <param name="NotCompared">How many documents have no place in the order, because no refresh has compared them as they are now.</param>
/// <param name="Closest">The first 100 documents in order of closeness to the topic, with what would decide each.</param>
/// <param name="Suggested">Close documents that no rule matches and that no person decided on.</param>
public sealed record SelectionTopicPreview(
    bool Available, int NotCompared, IReadOnlyList<SelectionTopicMatch> Closest, SelectionPreviewGroup Suggested);

/// <param name="Rule">The rule that matches it, counted from 1. Null when none does.</param>
/// <param name="PersonVerdict">What a person decided, which stands whatever the rules say. Null when nobody did.</param>
public sealed record SelectionTopicMatch(string Path, string Title, int? Rule, Verdict? PersonVerdict, bool Suggested);

/// <param name="Documents">The first of them, closest in meaning to the topic first.</param>
public sealed record SelectionPreviewGroup(int Count, IReadOnlyList<SelectionPreviewDocument> Documents);

public sealed record SelectionPreviewDocument(string Path, string Title);

/// <summary>What the document list is narrowed to. Everything set has to match.</summary>
/// <param name="Rule">A rule counted from 1, or "none" for the documents that match no rule.</param>
/// <param name="Suggested">Only documents that match no rule, that no person decided on, and that are among the closest to the topic.</param>
public sealed record SelectionFilter(
    string? Verdict = null, string? Method = null, string? Input = null, string? Text = null, bool Changed = false,
    string? Rule = null, bool Suggested = false);

/// <summary>The order of the document list within each verdict.</summary>
public enum SelectionOrder
{
    /// <summary>Closest in meaning to the topic first. By path where the documents have not been compared with it.</summary>
    Closest,

    /// <summary>Least close first, which puts a document that was included by mistake near the top.</summary>
    Furthest,
    Path,
}
