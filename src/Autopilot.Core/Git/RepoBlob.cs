namespace Autopilot.Core.Git;

/// <summary>One file of a commit: a symbolic link (mode 120000) has no content; a file over the limit has its size only.</summary>
public sealed record RepoBlob(bool IsSymbolicLink, long Size, byte[]? Content);
