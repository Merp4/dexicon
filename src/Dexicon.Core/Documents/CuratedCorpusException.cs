namespace Dexicon.Core.Documents;

/// <summary>An upload or attach to a curated corpus, whose documents are chosen in its selection.</summary>
public sealed class CuratedCorpusException(string corpusName) : ArgumentException(
    $"Corpus '{corpusName}' is curated: its documents are chosen in its selection. " +
    "Add the document to a corpus that the selection takes documents from.");
