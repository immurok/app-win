namespace ImmurokClient.Services;

public enum InjectionSubmitMode { Automatic, Enter, Button }

public sealed record InjectionSubmit(InjectionSubmitMode Mode = InjectionSubmitMode.Automatic,
    string AutomationId = "", string Name = "")
{
    public bool Matches(string id, string name) =>
        Mode == InjectionSubmitMode.Button &&
        (!string.IsNullOrWhiteSpace(AutomationId) || !string.IsNullOrWhiteSpace(Name)) &&
        (string.IsNullOrWhiteSpace(AutomationId) || AutomationId == id) &&
        (string.IsNullOrWhiteSpace(Name) || Name == name);
}
