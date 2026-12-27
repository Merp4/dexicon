namespace Dexicon.Core.Documents;

/// <summary>An upload or attach to a curated corpus, whose documents are chosen in its selection.</summary>
public sealed class CuratedCorpusException(string corpusName) : ArgumentException(
    $"Corpus '{corpusName}' is curated: its documents are chosen in its selection. " +
    "Uploaded documents are not offered to a selection. Put the file in a folder that one of its corpora indexes.");
