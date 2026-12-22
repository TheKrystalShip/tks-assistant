using System.Globalization;

using TheKrystalShip.Llm.Agent;
using TheKrystalShip.Llm.Files;
using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Harness.Profiles;
using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Harness.Images;

/// <summary>
/// The base tools <c>generate_image</c> and <c>view_image</c>. The first draws one picture and answers with
/// the job as it ran, which replays with the call so a follow-up works from those figures; the second shows
/// the model a picture it drew, which the model otherwise knows only by its job.
/// </summary>
internal static class ImageTools
{
    /// <summary>The account of a picture the model reads: what was drawn and how to ask for it again.</summary>
    public static string Account(ConversationImage image)
    {
        var job = image.Job;
        return $"Generated: image {image.Id} is in the chat for the person to keep or discard.\n"
            + $"prompt: \"{job.Prompt.Replace("\"", "'", StringComparison.Ordinal)}\"\n"
            + string.Create(CultureInfo.InvariantCulture,
                $"preset: {job.Preset}; seed: {job.Seed}; size: {job.Width}x{job.Height}; steps: {job.Steps}; cfg: {job.Cfg}\n")
            + $"For a variation, call {BaseTools.GenerateImage} again with the same seed and a changed prompt or aspect; "
            + $"another seed draws another picture. You do not see it; {BaseTools.ViewImage} with its id shows it, when the person asks about what it shows.";
    }

    /// <summary>Draws the model's picture.</summary>
    public static async Task<ToolOutput> GenerateAsync(
        LlmToolCall call, ImageService images, ImageContext context, bool allowed,
        Action<HarnessFrame> report, CancellationToken cancellationToken)
    {
        if (!allowed)
            return Failed("The person does not have permission to generate images here. Tell them; nothing was drawn.");

        var body = new ImageJobBody
        {
            Prompt = call.GetString("prompt") ?? "",
            Preset = call.GetString("preset"),
            Aspect = call.GetString("aspect"),
            Seed = Number(call.GetString("seed")),
        };

        var result = await images.DrawAsync(context, body, report, cancellationToken);
        if (result.Image is { } image)
            return ToolOutput.Card(Account(image), image, AgentContractsJsonContext.Default.ConversationImage) with { Outcome = "image" };

        var refusal = result.Refusal!;
        return Failed(refusal.Message + " " + refusal.Reason switch
        {
            ImageFailures.InvalidJob or ImageFailures.UnknownPreset => $"Fix the arguments and call {BaseTools.GenerateImage} again.",
            ImageFailures.Busy => "Tell the person the card is busy; do not call again now.",
            ImageFailures.Cancelled => "The person withdrew it; do not draw it again unless they ask.",
            _ => "Tell the person; nothing was drawn.",
        });
    }

    /// <summary>Shows the model one of the conversation's pictures.</summary>
    public static async Task<ToolOutput> ViewAsync(
        LlmToolCall call, IImageStore store, PictureReading pictures, ImageContext context, CancellationToken cancellationToken)
    {
        var id = call.GetString("id")?.Trim();
        if (string.IsNullOrEmpty(id))
            return Failed($"{BaseTools.ViewImage} needs an id: the picture's id from {BaseTools.GenerateImage}'s result.");

        var stored = await store.GetAsync(context.Plugin, id, cancellationToken);
        if (stored is null || stored.Owner != context.Owner || stored.ConversationId != context.ConversationKey)
            return Failed($"This conversation holds no picture with the id {id}; it may have been discarded or have expired. "
                + $"A picture the person attached is read with {BaseTools.Read}, under {FileTools.AttachmentsPath}.");

        if (!await pictures.ReadsAsync(cancellationToken))
            return Failed("You cannot read pictures; work from the job the result stated.");

        var shown = new LlmImage(stored.MimeType, stored.Read, $"image {id}", stored.Size)
        {
            HiddenAs = $"[You looked at image {id} here. It is no longer shown to you; call {BaseTools.ViewImage} with its id to see it again.]",
        };
        return new ToolOutput($"Shown: image {id} is attached below for this turn.", Outcome: "viewed", Images: [shown]);
    }

    private static ToolOutput Failed(string message) => new($"Failed: {message}", IsError: true);

    private static long? Number(string? text) =>
        long.TryParse(text?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var number) ? number : null;
}
