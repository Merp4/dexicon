namespace Dexicon.Core.Documents;

/// <summary>An upload or attach to a curated corpus, whose documents are chosen in its selection.</summary>
public sealed class CuratedCorpusException(string corpusName) : ArgumentException(
    $"Corpus '{corpusName}' is curated: it takes its documents from folders in other corpora, so a document cannot be uploaded to it. " +
    "Put the file in a folder that one of those corpora indexes.");
