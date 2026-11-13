namespace MemoryWorkbench.Core;

public static class CandidateKinds
{
    private static readonly HashSet<string> SupportedKinds =
    [
        "request",
        "claim",
        "test_result",
        "correction",
        "mail_sent",
        "mail_received",
        "mail_acknowledged",
        "ownership_accepted",
        "pause",
        "owner_resume",
        "readiness",
        "documentation",
        "untrusted_content",
        "open_question"
    ];

    public static bool IsSupported(string kind) => SupportedKinds.Contains(kind);
}
