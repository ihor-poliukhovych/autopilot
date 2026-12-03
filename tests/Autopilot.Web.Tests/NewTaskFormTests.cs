namespace Autopilot.Web.Tests;

/// <summary>Task 597: the New task form closes after a successful add and stays open, with its text, after a failed one.</summary>
public sealed class NewTaskFormTests
{
    [Fact]
    public void The_new_task_form_is_removed_after_a_successful_add_so_a_second_press_cannot_add_a_duplicate()
    {
        if (TasksHarness.Run("add-form-ok") is not { } r) return;
        Assert.True(r.GetProperty("opened").GetBoolean());
        Assert.False(r.GetProperty("stillOpen").GetBoolean());
        Assert.Equal(1, r.GetProperty("posts").GetInt32());
    }

    [Fact]
    public void The_new_task_form_stays_open_with_the_entered_text_after_a_failed_add()
    {
        if (TasksHarness.Run("add-form-fail") is not { } r) return;
        Assert.True(r.GetProperty("stillOpen").GetBoolean());
        Assert.Equal("My task", r.GetProperty("title").GetString());
        Assert.Equal("The story", r.GetProperty("body").GetString());
    }
}
