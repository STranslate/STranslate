using STranslate.Plugin.Translate.OpenAI;
using STranslate.Plugin.Translate.OpenAI.ViewModel;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace STranslate.Tests;

public class OpenAIAdditionalParametersTests
{
    [Theory]
    [InlineData(OpenAIApiMode.ChatCompletions, """{"MESSAGES":[]}""", "ReservedField MESSAGES")]
    [InlineData(OpenAIApiMode.Responses, """{"Store":true}""", "ReservedField Store")]
    [InlineData(OpenAIApiMode.Responses, """{"TEMPERATURE":0.2}""", "TemperatureField")]
    [InlineData(OpenAIApiMode.Responses, """{"stop":1,"stop":2}""", "DuplicateField stop")]
    [InlineData(OpenAIApiMode.ChatCompletions, """{"stop":1,"Stop":2}""", "DuplicateField Stop")]
    [InlineData(OpenAIApiMode.ChatCompletions, "[]", "ObjectRequired")]
    [InlineData(OpenAIApiMode.ChatCompletions, "{\r\n\"中文🙂\": ?}", "InvalidJsonAt 2 8")]
    [InlineData(OpenAIApiMode.ChatCompletions, """{"list":["\uD800"]}""", "InvalidJson")]
    public void InvalidSavedTextCanBeRepairedAndReportsTheSameErrorAsTheRequest(OpenAIApiMode mode, string text, string expected)
    {
        var editor = new AdditionalParametersEditor(mode, text, Translate);
        Assert.Equal(text, editor.Draft);
        Assert.False(editor.CanSave);
        Assert.False(editor.FormatJsonCommand.CanExecute(null));
        Assert.Null(editor.ValueToSave);
        Assert.Equal(expected, editor.Error);
        var error = Assert.Throws<FormatException>(() =>
            OpenAIProtocol.CreateRequest(mode, "test", [], 0.7, text, translate: Translate));
        Assert.Equal(editor.Error, error.Message);

        editor.Draft = """{"provider_option":{"temperature":0.2}}""";
        Assert.True(editor.CanSave);
        Assert.Equal(editor.Draft, editor.ValueToSave);
        Assert.Null(editor.Error);
    }

    [Theory]
    [InlineData(OpenAIApiMode.ChatCompletions, """{"input":null,"store":true}""")]
    [InlineData(OpenAIApiMode.Responses, """{"messages":[]}""")]
    public void OnlyFieldsManagedByTheCurrentModeAreReserved(OpenAIApiMode mode, string text)
    {
        var editor = new AdditionalParametersEditor(mode, text, Translate);
        Assert.Equal(text, editor.ValueToSave);
        var request = (JsonObject)OpenAIProtocol.CreateRequest(mode, "test", [], 0.7, editor.ValueToSave);
        foreach (var (key, value) in JsonNode.Parse(text)!.AsObject())
        {
            Assert.True(request.ContainsKey(key));
            Assert.True(JsonNode.DeepEquals(value, request[key]));
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData(" \r\n ")]
    [InlineData(" {\r\n} ")]
    public void EmptyDraftClearsParameters(string text)
    {
        var editor = new AdditionalParametersEditor(OpenAIApiMode.Responses, text, Translate);
        Assert.True(editor.CanSave);
        Assert.Equal(string.Empty, editor.ValueToSave);
    }

    [Fact]
    public void FormattingPreservesNestedValuesAndNumericLiteralsInTheRequest()
    {
        const string text = """{"stop":["结束",null],"options":{"seed":987654321098765432109876543210,"rate":1.2500e-20}}""";
        var editor = new AdditionalParametersEditor(OpenAIApiMode.ChatCompletions, text, Translate);
        Assert.Equal(text, editor.Draft);
        editor.FormatJsonCommand.Execute(null);

        Assert.Contains('\n', editor.Draft);
        Assert.Contains("结束", editor.Draft);
        var formatted = JsonElement.Parse(editor.ValueToSave!);
        Assert.True(JsonElement.DeepEquals(JsonElement.Parse(text), formatted));
        var request = OpenAIProtocol.CreateRequest(OpenAIApiMode.ChatCompletions, "test", [], 0.7, editor.ValueToSave);
        var options = JsonSerializer.SerializeToElement(request).GetProperty("options");
        Assert.Equal("987654321098765432109876543210", options.GetProperty("seed").GetRawText());
        Assert.Equal("1.2500e-20", options.GetProperty("rate").GetRawText());
    }

    private static string Translate(string key) => key.Split('_')[^1] switch
    {
        "InvalidJsonAt" => "InvalidJsonAt {0} {1}",
        "DuplicateField" => "DuplicateField {0}",
        "ReservedField" => "ReservedField {0}",
        var name => name
    };
}
