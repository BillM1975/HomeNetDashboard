using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using NetDash.Core;

namespace NetDash.App;

/// <summary>Asks for an exact time for a one-off schedule change. Changes nothing by itself.</summary>
public partial class PickTimeWindow : Window
{
    private readonly RouterSchedule _schedule;
    private readonly TempRuleKind _kind;

    /// <summary>The change for the chosen time; set when the dialog returns true.</summary>
    public ScheduleChanges.Choice? Choice { get; private set; }

    public PickTimeWindow(RouterSchedule schedule, TempRuleKind kind)
    {
        InitializeComponent();
        _schedule = schedule;
        _kind = kind;
        Heading.Text = kind is TempRuleKind.StartEarly or TempRuleKind.StartLate
            ? $"When should {schedule.Name} start?"
            : $"When should {schedule.Name} end?";
        if (ScheduleTimes.Range(schedule, kind, DateTime.Now) is { } range)
            TimeBox.ItemsSource = ScheduleTimes.Suggestions(range).Select(t => t.ToString("h:mm tt")).ToList();
        Check();
        Loaded += (_, _) => TimeBox.Focus();
    }

    private void TimeBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_schedule is not null) Check(); // null during InitializeComponent
    }

    private void Check()
    {
        var now = DateTime.Now;
        (Choice, var problem) = ScheduleTimes.Resolve(_schedule, _kind, TimeBox.Text, now);
        NextButton.IsEnabled = Choice is not null;
        Hint.Text = problem ?? (_kind switch
        {
            TempRuleKind.StartEarly => $"Starts {ScheduleStatus.WhenText(Choice!.Start, now)}",
            TempRuleKind.StartLate => $"Starts {ScheduleStatus.WhenText(Choice!.Until, now)}",
            TempRuleKind.EndEarly => $"Ends {ScheduleStatus.WhenText(Choice!.Start, now)}",
            _ => $"Ends {ScheduleStatus.WhenText(Choice!.Until, now)}",
        });
        Hint.Foreground = (Brush)FindResource(problem is null ? "Text" : "Muted");
    }

    private void Next_Click(object sender, RoutedEventArgs e)
    {
        Check(); // the clock may have moved on since the last keystroke
        if (Choice is not null) DialogResult = true;
    }
}
