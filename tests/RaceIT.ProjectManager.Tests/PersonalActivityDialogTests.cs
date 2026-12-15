using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.HtmlRendering.Infrastructure;
using Microsoft.AspNetCore.Components.RenderTree;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.JSInterop;
using RaceIT.ProjectManager.Components.Forms;
using Fixture = RaceIT.ProjectManager.Tests.DefaultWeekPreferenceTests.Fixture;

namespace RaceIT.ProjectManager.Tests;

public sealed class PersonalActivityDialogTests
{
    [Theory]
    [InlineData("10:00", "11:00")]
    [InlineData("10:00:00", "11:00:00.000")]
    public async Task Changing_both_native_time_inputs_saves_the_edited_minutes(string start, string end)
    {
        await using var fixture = await Fixture.CreateAsync();
        await using var provider = new ServiceCollection().AddLogging().AddSingleton(fixture.Personal(2))
            .AddSingleton<IJSRuntime, StaticJs>().BuildServiceProvider();
        await using var renderer = new DialogRenderer(provider);
        var monday = DefaultWeekPreferenceTests.Monday;
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var dialog = renderer.CreateDialog();
            var page = renderer.BeginRenderingComponent(dialog,
                ParameterView.FromDictionary(new Dictionary<string, object?> { [nameof(dialog.IsOwner)] = true }));
            await dialog.OpenNewAsync(monday, "week-new-personal");
            var date = monday.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);

            // A cleared or subminute edit cannot silently submit the previously displayed default.
            foreach (var invalid in new[] { "", $"{date}T09:01:01" })
            {
                await renderer.ChangeDateAsync(dialog, 0, $"{date}T09:01");
                await renderer.ChangeDateAsync(dialog, 0, invalid);
                await renderer.SubmitAsync(dialog);
                Assert.True(dialog.IsOpen);
                Assert.Empty((await fixture.Plan(2).GetWeekAsync(monday)).PersonalActivities);
            }

            await renderer.ChangeDateAsync(dialog, 0, $"{date}T{start}");
            await renderer.ChangeDateAsync(dialog, 1, $"{date}T{end}");
            Assert.Contains($"value=\"{date}T10:00\"", page.ToHtmlString());
            Assert.Contains($"value=\"{date}T11:00\"", page.ToHtmlString());
            await renderer.SubmitAsync(dialog);
            Assert.False(dialog.IsOpen);
        });
        var saved = Assert.Single((await fixture.Plan(2).GetWeekAsync(monday)).PersonalActivities);
        Assert.Equal(monday.ToDateTime(new TimeOnly(10, 0)), saved.Start);
        Assert.Equal(monday.ToDateTime(new TimeOnly(11, 0)), saved.End);
    }

    [Fact]
    public async Task Submitting_immediately_after_typing_persists_the_latest_title_and_description()
    {
        await using var fixture = await Fixture.CreateAsync();
        await using var provider = new ServiceCollection().AddLogging().AddSingleton(fixture.Personal(2))
            .AddSingleton<IJSRuntime, StaticJs>().BuildServiceProvider();
        await using var renderer = new DialogRenderer(provider);
        var monday = DefaultWeekPreferenceTests.Monday;
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var dialog = renderer.CreateDialog();
            var page = renderer.BeginRenderingComponent(dialog,
                ParameterView.FromDictionary(new Dictionary<string, object?> { [nameof(dialog.IsOwner)] = true }));
            await dialog.OpenNewAsync(monday, "week-new-personal");
            await renderer.TypeAsync(dialog, "input", "Cita QA");
            await renderer.TypeAsync(dialog, "textarea", "Detalle");
            await renderer.TypeAsync(dialog, "textarea", "Detalle privado QA");
            await renderer.SubmitAsync(dialog);

            var saved = Assert.Single((await fixture.Plan(2).GetWeekAsync(monday)).PersonalActivities);
            Assert.Equal("Cita QA", saved.Title);
            Assert.Equal("Detalle privado QA", saved.Description);
            dialog.OpenDetail(saved, "week-personal");
            Assert.Contains("Detalle privado QA", page.ToHtmlString());
        });
    }

    // Dispatch the actual Razor handlers on the rendered controls, including the form's submit event.
#pragma warning disable BL0006
    private sealed class DialogRenderer(IServiceProvider services)
        : StaticHtmlRenderer(services, services.GetRequiredService<ILoggerFactory>())
    {
        public PersonalActivityDialog CreateDialog() => (PersonalActivityDialog)InstantiateComponent(typeof(PersonalActivityDialog));

        public Task ChangeDateAsync(PersonalActivityDialog dialog, int field, string value) =>
            DispatchEventAsync(Events(dialog, "onchange", "datetime-local").ElementAt(field), null, new ChangeEventArgs { Value = value });

        public Task SubmitAsync(PersonalActivityDialog dialog) =>
            DispatchEventAsync(Events(dialog, "onsubmit", null).Single(), null, EventArgs.Empty);

        public Task TypeAsync(PersonalActivityDialog dialog, string element, string value) =>
            DispatchEventAsync(Events(dialog, "oninput", null, element).Single(), null, new ChangeEventArgs { Value = value });

        private IEnumerable<ulong> Events(PersonalActivityDialog dialog, string eventName, string? inputType, string? element = null)
        {
            var root = GetCurrentRenderTreeFrames(GetComponentState(dialog).ComponentId);
            var modal = root.Array.Take(root.Count).Single(f => f.FrameType == RenderTreeFrameType.Component && f.Component is WorkDialog);
            var tree = GetCurrentRenderTreeFrames(modal.ComponentId);
            for (var i = 0; i < tree.Count; i++)
            {
                if (tree.Array[i].FrameType != RenderTreeFrameType.Element) continue;
                if (element is not null && tree.Array[i].ElementName != element) continue;
                var attributes = tree.Array.Skip(i + 1).TakeWhile(f => f.FrameType == RenderTreeFrameType.Attribute);
                if (inputType is not null && !attributes.Any(a => a.AttributeName == "type" && Equals(a.AttributeValue, inputType))) continue;
                foreach (var attribute in attributes.Where(a => a.AttributeName == eventName))
                    yield return attribute.AttributeEventHandlerId;
            }
        }
    }
#pragma warning restore BL0006

    private sealed class StaticJs : IJSRuntime
    {
        public ValueTask<T> InvokeAsync<T>(string name, object?[]? args) => throw new NotSupportedException();
        public ValueTask<T> InvokeAsync<T>(string name, CancellationToken token, object?[]? args) => throw new NotSupportedException();
    }
}
