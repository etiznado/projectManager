using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.AspNetCore.Components.HtmlRendering.Infrastructure;
using Microsoft.AspNetCore.Components.RenderTree;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.JSInterop;
using RaceIT.ProjectManager.Components.Forms;
using RaceIT.ProjectManager.Components.Layout;
using RaceIT.ProjectManager.Components.Pages;
using RaceIT.ProjectManager.Services;

namespace RaceIT.ProjectManager.Tests;

// Dispatch the actual Razor handlers on the rendered controls, including the form's submit event.
#pragma warning disable BL0006
internal sealed class DialogRenderer(IServiceProvider services)
    : StaticHtmlRenderer(services, services.GetRequiredService<ILoggerFactory>())
{
    public PersonalActivityDialog CreateDialog() => (PersonalActivityDialog)InstantiateComponent(typeof(PersonalActivityDialog));
    public WeekAbsenceDialog CreateAbsenceDialog() => (WeekAbsenceDialog)InstantiateComponent(typeof(WeekAbsenceDialog));
    public NotificationBell CreateBell() => (NotificationBell)InstantiateComponent(typeof(NotificationBell));
    public MyWeek CreateWeek() => (MyWeek)InstantiateComponent(typeof(MyWeek));
    public ActivityForm ActivityFormOf(MyWeek week)
    {
        var tree = GetCurrentRenderTreeFrames(GetComponentState(week).ComponentId);
        return Assert.Single(tree.Array.Take(tree.Count).Where(frame => frame.FrameType == RenderTreeFrameType.Component)
            .Select(frame => frame.Component).OfType<ActivityForm>());
    }

    public ActivityInput ActivityInputOf(ActivityForm form)
    {
        var tree = GetCurrentRenderTreeFrames(GetComponentState(form).ComponentId);
        return Assert.IsType<ActivityInput>(tree.Array.Take(tree.Count).Single(frame =>
            frame.FrameType == RenderTreeFrameType.Attribute && frame.AttributeName == nameof(EditForm.Model)).AttributeValue);
    }
    public WeekAbsenceDialog AbsenceDialogOf(MyWeek week)
    {
        var tree = GetCurrentRenderTreeFrames(GetComponentState(week).ComponentId);
        return tree.Array.Take(tree.Count).Select(frame => frame.FrameType == RenderTreeFrameType.Component ? frame.Component : null)
            .OfType<WeekAbsenceDialog>().Single();
    }

    public Task CheckDayAsync(WeekAbsenceDialog dialog, int day) =>
        DispatchEventAsync(Events(dialog, "onchange", "checkbox").ElementAt(day), null, new ChangeEventArgs { Value = true });

    public Task SetHoursAsync(WeekAbsenceDialog dialog, int field, string hours) =>
        DispatchEventAsync(Events(dialog, "oninput", "number").ElementAt(field), null, new ChangeEventArgs { Value = hours });

    public Task ChangeAbsenceTypeAsync(WeekAbsenceDialog dialog, string choice) =>
        DispatchEventAsync(Events(dialog, "onchange", null, "select").Single(), null, new ChangeEventArgs { Value = choice });

    public Task ClickAsync(IComponent dialog, string label) =>
        DispatchEventAsync(Events(dialog, "onclick", null, "button", label).Single(), null, new Microsoft.AspNetCore.Components.Web.MouseEventArgs());

    public Task ClickAccessibleAsync(IComponent dialog, string label, int index) =>
        DispatchEventAsync(Events(dialog, "onclick", null, "button", accessibleLabel: label).ElementAt(index), null,
            new Microsoft.AspNetCore.Components.Web.MouseEventArgs());

    public Task ClickByIdAsync(MyWeek week, string id) =>
        DispatchEventAsync(Events(week, "onclick", null, "button", id: id).Single(), null, new Microsoft.AspNetCore.Components.Web.MouseEventArgs());

    public Task ChangeDateAsync(PersonalActivityDialog dialog, int field, string value) =>
        DispatchEventAsync(Events(dialog, "onchange", "datetime-local").ElementAt(field), null, new ChangeEventArgs { Value = value });

    public Task SubmitAsync(IComponent dialog) =>
        DispatchEventAsync(Events(dialog, "onsubmit", null).Single(), null, EventArgs.Empty);

    public Task TypeAsync(PersonalActivityDialog dialog, string element, string value) =>
        DispatchEventAsync(Events(dialog, "oninput", null, element).Single(), null, new ChangeEventArgs { Value = value });

    private IEnumerable<ulong> Events(IComponent dialog, string eventName, string? inputType, string? element = null,
        string? label = null, string? id = null, string? accessibleLabel = null)
    {
        var root = GetCurrentRenderTreeFrames(GetComponentState(dialog).ComponentId);
        var tree = dialog switch
        {
            MyWeek or NotificationBell => root,
            ActivityForm => GetCurrentRenderTreeFrames(root.Array.Take(root.Count)
                .Single(f => f.FrameType == RenderTreeFrameType.Component && f.Component is EditForm).ComponentId),
            _ => GetCurrentRenderTreeFrames(root.Array.Take(root.Count)
                .Single(f => f.FrameType == RenderTreeFrameType.Component && f.Component is WorkDialog).ComponentId)
        };
        for (var i = 0; i < tree.Count; i++)
        {
            if (tree.Array[i].FrameType != RenderTreeFrameType.Element) continue;
            if (element is not null && tree.Array[i].ElementName != element) continue;
            if (label is not null && !tree.Array.Skip(i + 1).Take(tree.Array[i].ElementSubtreeLength - 1)
                .Any(f => f.FrameType == RenderTreeFrameType.Text && f.TextContent.Trim() == label
                    || f.FrameType == RenderTreeFrameType.Markup && System.Net.WebUtility.HtmlDecode(f.MarkupContent).Trim() == label)) continue;
            var attributes = tree.Array.Skip(i + 1).TakeWhile(f => f.FrameType == RenderTreeFrameType.Attribute);
            if (id is not null && !attributes.Any(a => a.AttributeName == "id" && Equals(a.AttributeValue, id))) continue;
            if (accessibleLabel is not null && !attributes.Any(a => a.AttributeName == "aria-label" && Equals(a.AttributeValue, accessibleLabel))) continue;
            if (inputType is not null && !attributes.Any(a => a.AttributeName == "type" && Equals(a.AttributeValue, inputType))) continue;
            foreach (var attribute in attributes.Where(a => a.AttributeName == eventName))
                yield return attribute.AttributeEventHandlerId;
        }
    }
}
#pragma warning restore BL0006

internal sealed class StaticJs : IJSRuntime
{
    public ValueTask<T> InvokeAsync<T>(string name, object?[]? args) => throw new NotSupportedException();
    public ValueTask<T> InvokeAsync<T>(string name, CancellationToken token, object?[]? args) => throw new NotSupportedException();
}
