namespace Dexicon.Core.Documents;

/// <summary>
/// Different content was sent under the name of a document the corpus already holds, by a caller that may
/// not replace one. A replacement takes the old version out of the corpus, so it needs what a detach needs
/// (D-40). An <see cref="ArgumentException"/>, so a batch upload lists the file under <c>failed</c> and goes
/// on with the rest. The message goes to the caller, so it names no parameter.
/// </summary>
public sealed class ReplaceNotAllowedException(string fileName) : ArgumentException(
    $"'{fileName}' is already a document in this corpus, with different content. Replacing it removes the old "
    + "version, which needs the 'destroy' scope. Send it under another name, or ask whoever runs Dexicon to "
    + "grant 'destroy' on the Access page.");
