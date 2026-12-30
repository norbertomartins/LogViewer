using System.Collections.ObjectModel;
using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LogViewer.App.Localization;
using LogViewer.App.Services;
using LogViewer.Core.Redaction;

namespace LogViewer.App.ViewModels;

/// <summary>One editable custom rule in the "Sensitive data" editor.</summary>
public sealed partial class RedactionRuleItemViewModel : ObservableObject
{
    public RedactionRuleItemViewModel(RedactionRule rule)
    {
        Id = rule.Id;
        _name = rule.Name;
        _pattern = rule.Pattern;
        _isRegex = rule.IsRegex;
        _isCaseSensitive = rule.IsCaseSensitive;
        _isEnabled = rule.IsEnabled;
        Validate();
    }

    public string Id { get; }

    [ObservableProperty]
    private string _name;

    [ObservableProperty]
    private string _pattern;

    [ObservableProperty]
    private bool _isRegex;

    [ObservableProperty]
    private bool _isCaseSensitive;

    [ObservableProperty]
    private bool _isEnabled;

    [ObservableProperty]
    private string? _error;

    partial void OnPatternChanged(string value) => Validate();

    partial void OnIsRegexChanged(bool value) => Validate();

    private void Validate() =>
        Error = string.IsNullOrEmpty(Pattern) ? Loc.Get("Redaction_EmptyPattern") : RedactionRule.Validate(ToRule());

    public RedactionRule ToRule() => new()
    {
        Id = Id,
        Name = (Name ?? string.Empty).Trim(),
        Pattern = Pattern ?? string.Empty,
        IsRegex = IsRegex,
        IsCaseSensitive = IsCaseSensitive,
        IsEnabled = IsEnabled,
    };
}

/// <summary>Backs the "Sensitive data" editor: what to hide, custom rules and a live preview on sample lines.</summary>
public sealed partial class RedactionEditorViewModel : ObservableObject, IRedactedCopyHost
{
    public RedactionEditorViewModel(RedactionSettings settings, IEnumerable<string>? sampleLines = null)
    {
        // The sample is made of real log lines: copying it is redacted when the saved or the edited settings say so.
        Redaction = new RedactionService(() => Enabled ? ToSettings() : settings, null);
        _enabled = settings.Enabled;
        _hideSecrets = settings.HideSecrets;
        _hideEmails = settings.HideEmails;
        _hideIpAddresses = settings.HideIpAddresses;
        Rules = new ObservableCollection<RedactionRuleItemViewModel>(
            (settings.CustomRules ?? []).Select(r => new RedactionRuleItemViewModel(r)));
        foreach (var item in Rules)
        {
            item.PropertyChanged += OnRuleChanged;
        }

        _sampleText = string.Join(Environment.NewLine, sampleLines ?? []);
        SelectedRule = Rules.FirstOrDefault();
        Recompute();
    }

    public ObservableCollection<RedactionRuleItemViewModel> Rules { get; }

    public RedactionService Redaction { get; }

    [ObservableProperty]
    private string? _statusMessage;

    [ObservableProperty]
    private bool _enabled;

    [ObservableProperty]
    private bool _hideSecrets;

    [ObservableProperty]
    private bool _hideEmails;

    [ObservableProperty]
    private bool _hideIpAddresses;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RemoveRuleCommand))]
    private RedactionRuleItemViewModel? _selectedRule;

    [ObservableProperty]
    private string _sampleText;

    [ObservableProperty]
    private string _sampleResult = string.Empty;

    [ObservableProperty]
    private string? _sampleSummary;

    /// <summary>A disabled rule may be left unfinished; an enabled one must work.</summary>
    public bool CanSave => Rules.All(r => !r.IsEnabled || r.Error is null);

    partial void OnHideSecretsChanged(bool value) => Recompute();

    partial void OnHideEmailsChanged(bool value) => Recompute();

    partial void OnHideIpAddressesChanged(bool value) => Recompute();

    partial void OnSampleTextChanged(string value) => Recompute();

    private void OnRuleChanged(object? sender, PropertyChangedEventArgs e)
    {
        OnPropertyChanged(nameof(CanSave));
        if (e.PropertyName != nameof(RedactionRuleItemViewModel.Error))
        {
            Recompute();
        }
    }

    /// <summary>The preview shows the effect of the rules below, whether or not the master switch is on.</summary>
    private void Recompute()
    {
        try
        {
            var redactor = new Redactor(ToSettings());
            SampleResult = redactor.Redact(SampleText);
            SampleSummary = new RedactionPreviewViewModel(string.Empty, redactor.Summary).Summary;
        }
        catch (RedactionException ex)
        {
            SampleResult = string.Empty;
            SampleSummary = ex is InvalidRedactionRuleException invalid
                ? Loc.Format("Vm_Redaction_InvalidRule", invalid.RuleName)
                : Loc.Format("Vm_Redaction_Failed", ex.Message);
        }
    }

    [RelayCommand]
    private void AddRule()
    {
        var item = new RedactionRuleItemViewModel(new RedactionRule { Name = Loc.Get("Vm_Redaction_NewRuleName") });
        item.PropertyChanged += OnRuleChanged;
        Rules.Add(item);
        SelectedRule = item;
        OnPropertyChanged(nameof(CanSave));
        Recompute();
    }

    [RelayCommand(CanExecute = nameof(HasSelection))]
    private void RemoveRule()
    {
        if (SelectedRule is not { } item)
        {
            return;
        }

        var index = Rules.IndexOf(item);
        item.PropertyChanged -= OnRuleChanged;
        Rules.Remove(item);
        SelectedRule = Rules.Count == 0 ? null : Rules[Math.Min(index, Rules.Count - 1)];
        OnPropertyChanged(nameof(CanSave));
        Recompute();
    }

    private bool HasSelection() => SelectedRule is not null;

    public RedactionSettings ToSettings() => new()
    {
        Enabled = Enabled,
        HideSecrets = HideSecrets,
        HideEmails = HideEmails,
        HideIpAddresses = HideIpAddresses,
        CustomRules = [.. Rules.Select(r => r.ToRule())],
    };
}
