using System;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Input;

namespace GenShin_Launcher_Plus.Controls;

/// <summary>
/// A Fluent navigation item for the launcher's existing command-based page host.
/// WPF UI's page-navigation item requires a NavigationView owner and page types;
/// this adapter keeps its appearance while exposing an accessible command action.
/// </summary>
public sealed class NavigationActionItem : Wpf.Ui.Controls.NavigationViewItem
{
    protected override void OnClick()
    {
        RaiseEvent(new RoutedEventArgs(ClickEvent, this));
        if (Command is RoutedCommand routed)
        {
            var target = CommandTarget ?? this;
            if (routed.CanExecute(CommandParameter, target)) routed.Execute(CommandParameter, target);
        }
        else if (Command?.CanExecute(CommandParameter) == true) Command.Execute(CommandParameter);
    }

    protected override AutomationPeer OnCreateAutomationPeer() => new CommandPeer(this);

    private sealed class CommandPeer(NavigationActionItem item) : FrameworkElementAutomationPeer(item), IInvokeProvider
    {
        protected override string GetClassNameCore() => nameof(NavigationActionItem);
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Button;
        protected override string GetNameCore()
        {
            string name = base.GetNameCore();
            return string.IsNullOrWhiteSpace(name) ? item.Content?.ToString() ?? "" : name;
        }
        public override object? GetPattern(PatternInterface patternInterface)
            => patternInterface == PatternInterface.Invoke ? this : base.GetPattern(patternInterface);
        public void Invoke()
        {
            if (!item.IsEnabled) throw new ElementNotEnabledException();
            item.Dispatcher.Invoke((Action)item.OnClick);
            RaiseAutomationEvent(AutomationEvents.InvokePatternOnInvoked);
        }
    }
}
