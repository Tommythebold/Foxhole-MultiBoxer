namespace FoxholeMultiboxer.Models;
public sealed class WorkflowPreset
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "New workflow";
    public List<Guid> AccountIds { get; set; } = [];
    public bool CloseFoxhole { get; set; }
    public bool CloseSteam { get; set; }
    public bool LaunchSteam { get; set; }
    public bool LaunchFoxhole { get; set; }
    public bool KeepOnline { get; set; }
    public int MaxOnline { get; set; } = 1;
}
