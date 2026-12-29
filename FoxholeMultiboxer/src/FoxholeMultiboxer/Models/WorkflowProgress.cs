namespace FoxholeMultiboxer.Models;

public sealed record WorkflowProgress(int CompletedAccounts, int TotalAccounts, string AccountName, string Status);
