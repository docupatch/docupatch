using System.Xml.Linq;
using DocuPatch.Engine;
using DocuPatch.Exceptions;
using DocuPatch.Models;
using Microsoft.Extensions.Logging;

namespace DocuPatch.Commands;

/// <summary>
/// Handles image operations:
/// - Add inline image
/// - Add floating image
/// - Delete image
/// - Replace image
/// </summary>
public class ImageCommands : ICommandHandler
{
    private readonly ILogger<ImageCommands> _logger;

    // EMU conversion constants (English Metric Units)
    private const int EmuPerInch = 914400;
    private const int EmuPerCm = 360000;
    private const int EmuPerPixel = 9525; // At 96 DPI
    private const int EmuPerPoint = 12700;

    public ImageCommands(ILogger<ImageCommands> logger)
    {
        _logger = logger;
    }

    public void Execute(Command command, CommandContext context, CommandResult result)
    {
        var commandType = command.GetCommandType();

        switch (commandType)
        {
            case CommandType.AddImage:
                AddImage(command, context, result);
                break;
            case CommandType.DeleteImage:
                DeleteImage(command, context, result);
                break;
            case CommandType.ReplaceImage:
                ReplaceImage(command, context, result);
                break;
            case CommandType.MoveImage:
                MoveImage(command, context, result);
                break;
            default:
                throw new InvalidCommandException($"ImageCommands cannot handle: {commandType}");
        }
    }

    private void AddImage(Command command, CommandContext context, CommandResult result)
    {
        var targetId = context.ResolveTargetId(command.AddImage!);
        var paragraph = context.GetTargetElement(targetId);
        var paraId = paragraph.Attribute(Namespaces.W14 + "paraId")?.Value ?? targetId;
        var partUri = context.GetPartNameForElement(paragraph);
        RunBuilder.ValidateText(command.Alt, "Alt text");

        // An inline image ignores these, so reject them rather than report success and change nothing
        if (command.Floating != true && (command.Position != null || command.Wrap != null))
            throw new InvalidCommandException("Position and wrap require a floating image",
                "Add \"floating\": true, or use \"at\" to place an inline picture in the text.");
        var textWidthEmu = TextWidthEmu(context, paragraph);
        ParsePosition(command.Position, textWidthEmu);

        // Get image data from source
        var (imageData, format) = GetImageData(command);

        // Determine size
        var (widthEmu, heightEmu) = CalculateSize(command, imageData, textWidthEmu);

        // Add image to package and get relationship ID
        var extension = format ?? DetermineExtension(imageData);
        var rId = context.Writer.AddImage(context.Structure, partUri, imageData, extension);

        // Generate IDs for the drawing
        var docPrId = context.IdRegistry.GenerateDocPrId();
        var picId = context.IdRegistry.GeneratePicId();

        // Build drawing element
        XElement drawing;
        if (command.Floating == true)
        {
            drawing = BuildFloatingImage(rId, widthEmu, heightEmu, docPrId, picId, command, textWidthEmu);
        }
        else
        {
            drawing = BuildInlineImage(rId, widthEmu, heightEmu, docPrId, picId, command);
        }

        // Create run containing the drawing
        var run = new XElement(Namespaces.W + "r", drawing);

        // Insert into paragraph
        CommandHelpers.PlaceInline(paragraph, command, run);

        // Mark document as dirty
        context.Writer.MarkDirty(context.Structure, partUri);

        result.CreatedId = $"img-{docPrId}";
        result.Details = $"Added {(command.Floating == true ? "floating" : "inline")} image to {paraId}";
        _logger.LogDebug("Added image {DocPrId} to paragraph {ParaId}", docPrId, paraId);
    }

    private void DeleteImage(Command command, CommandContext context, CommandResult result)
    {
        var targetId = context.ResolveTargetId(command.DeleteImage!);
        var paragraph = context.GetTargetElement(targetId);
        var paraId = paragraph.Attribute(Namespaces.W14 + "paraId")?.Value ?? targetId;
        var partUri = context.GetPartNameForElement(paragraph);

        // Only pictures are deleted; charts, SmartArt, shapes, and text boxes are left alone.
        var drawings = SelectPictureDrawings(paragraph, paraId, command.Index, "delete");

        var removedRelationshipIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var drawing in drawings)
        {
            var removable = GetPictureContent(drawing);

            // Per plan Section 6.1.5: Clean up relationships when deleting images
            // Extract every relationship the picture uses (embedded/linked image, click hyperlink, SVG, ...);
            // each is deleted below only if nothing else in the part still references it.
            foreach (var attribute in removable.DescendantsAndSelf().Attributes()
                         .Where(a => a.Name.Namespace == Namespaces.R))
            {
                removedRelationshipIds.Add(attribute.Value);
            }

            RemovePictureContent(removable);
        }

        foreach (var rId in removedRelationshipIds)
        {
            context.Writer.DeleteRelationshipIfUnused(context.Structure, partUri, rId);
        }

        // Mark document as dirty
        context.Writer.MarkDirty(context.Structure, partUri);

        result.DeletedId = $"picture in {paraId}";
        result.Details = $"Deleted {drawings.Count} image(s) from {paraId}";
        _logger.LogDebug("Deleted {Count} images from paragraph {ParaId}", drawings.Count, paraId);
    }

    /// <summary>
    /// A picture wrapped in mc:AlternateContent travels with its fallback representation.
    /// </summary>
    private static XElement GetPictureContent(XElement drawing) =>
        drawing.Parent?.Name == Namespaces.Mc + "Choice" &&
        drawing.Parent.Parent is { } alternate &&
        alternate.Name == Namespaces.Mc + "AlternateContent" && alternate.Parent?.Name == Namespaces.W + "r"
            ? alternate
            : drawing;

    private static void RemovePictureContent(XElement content)
    {
        // Remove the containing run if it only contains the drawing
        var parentRun = content.Parent;
        if (parentRun?.Name == Namespaces.W + "r" &&
            !parentRun.Elements().Any(e => e != content && e.Name != Namespaces.W + "rPr"))
        {
            parentRun.Remove();
        }
        else
        {
            content.Remove();
        }
    }

    /// <summary>
    /// Moves a picture within its paragraph or to another paragraph in the same document part.
    /// The drawing is kept as it is, so crop, size, wrapping, and alt text survive.
    /// </summary>
    private void MoveImage(Command command, CommandContext context, CommandResult result)
    {
        if (command.At == null && command.To == null)
            throw new InvalidCommandException("move_image requires 'at', 'to', or both",
                "Use \"at\" (start, end, or a text character index) and optionally \"to\" with a destination paragraph ID.");

        var targetId = context.ResolveTargetId(command.MoveImage!);
        var source = context.GetTargetElement(targetId);
        var paraId = source.Attribute(Namespaces.W14 + "paraId")?.Value ?? targetId;
        var destination = command.To == null ? source : context.GetTargetElement(context.ResolveTargetId(command.To));
        var destinationId = destination.Attribute(Namespaces.W14 + "paraId")?.Value ?? command.To;
        if (destination.Name != Namespaces.W + "p")
            throw new InvalidCommandException($"Cannot move an image to '{destinationId}': element is a '{destination.Name.LocalName}', not a 'p'");

        var partUri = context.GetPartNameForElement(source);
        if (context.GetPartNameForElement(destination) != partUri)
            throw new InvalidCommandException(
                "move_image cannot move a picture between document parts, such as from a header to the body",
                "Use delete_image and add_image, or move it within the same part.");

        var content = GetPictureContent(SelectPictureDrawings(source, paraId, command.Index, "move").Single());
        if (content.Parent is not { } run || run.Name != Namespaces.W + "r" || run.Parent != source)
            throw new InvalidCommandException(
                $"The picture in {paraId} is inside a link, content control, or fallback content and cannot be moved",
                "Only pictures in ordinary paragraph runs can be moved.");

        var moved = new XElement(run.Name, run.Attributes(), run.Element(Namespaces.W + "rPr"), new XElement(content));
        RemovePictureContent(content);
        CommandHelpers.PlaceInline(destination, command, moved);

        context.Writer.MarkDirty(context.Structure, partUri);

        result.ModifiedId = paraId;
        result.Details = destination == source
            ? $"Moved image within {paraId}"
            : $"Moved image from {paraId} to {destinationId}";
        _logger.LogDebug("Moved image from {ParaId} to {DestinationId}", paraId, destinationId);
    }

    private void ReplaceImage(Command command, CommandContext context, CommandResult result)
    {
        var targetId = context.ResolveTargetId(command.ReplaceImage!);
        var paragraph = context.GetTargetElement(targetId);
        var paraId = paragraph.Attribute(Namespaces.W14 + "paraId")?.Value ?? targetId;
        var partUri = context.GetPartNameForElement(paragraph);
        var textWidthEmu = TextWidthEmu(context, paragraph);

        RunBuilder.ValidateText(command.Alt, "Alt text");

        // Find existing picture (charts, shapes, and other drawings are not replaceable images)
        var existingDrawing = SelectPictureDrawings(paragraph, paraId, command.Index, "replace").Single();
        var oldRId = existingDrawing.Descendants(Namespaces.A + "blip")
            .FirstOrDefault()?.Attribute(Namespaces.R + "embed")?.Value ??
            existingDrawing.Descendants(Namespaces.A + "blip").FirstOrDefault()?.Attribute(Namespaces.R + "link")?.Value;

        // Preserve existing size if not specified
        var existingExtent = existingDrawing.Descendants(Namespaces.Wp + "extent").FirstOrDefault();
        var preserveWidth = command.Width == null && existingExtent != null;
        var preserveHeight = command.Height == null && existingExtent != null;

        int widthEmu, heightEmu;
        
        // Get new image data
        var (imageData, format) = GetImageData(command);

        if (preserveWidth && preserveHeight && existingExtent != null)
        {
            // Use existing dimensions
            widthEmu = int.Parse(existingExtent.Attribute("cx")?.Value ?? "914400");
            heightEmu = int.Parse(existingExtent.Attribute("cy")?.Value ?? "914400");
        }
        else
        {
            // Calculate new size
            (widthEmu, heightEmu) = CalculateSize(command, imageData, textWidthEmu);
        }

        // Add new image to package
        var extension = format ?? DetermineExtension(imageData);
        var rId = context.Writer.AddImage(context.Structure, partUri, imageData, extension);

        // Keep the original drawing tree: position, wrapping, crop, transforms,
        // extensions and accessibility metadata belong to the existing image.
        var newDrawing = new XElement(existingDrawing);
        var wasFloating = existingDrawing.Element(Namespaces.Wp + "anchor") != null;
        var floating = command.Floating ?? wasFloating;
        if (!floating && (command.Position != null || command.Wrap != null))
            throw new InvalidCommandException("Position and wrap require a floating image");

        if (floating != wasFloating)
        {
            var docPrId = context.IdRegistry.GenerateDocPrId();
            var picId = context.IdRegistry.GeneratePicId();
            newDrawing = floating
                ? BuildFloatingImage(rId, widthEmu, heightEmu, docPrId, picId, command, textWidthEmu)
                : BuildInlineImage(rId, widthEmu, heightEmu, docPrId, picId, command);
            foreach (var name in new[] { Namespaces.A + "graphic", Namespaces.Wp + "docPr",
                         Namespaces.Wp + "effectExtent", Namespaces.Wp + "cNvGraphicFramePr" })
            {
                var original = existingDrawing.Descendants(name).FirstOrDefault();
                var generated = newDrawing.Descendants(name).FirstOrDefault();
                if (original != null && generated != null) generated.ReplaceWith(new XElement(original));
            }
        }
        var blip = newDrawing.Descendants(Namespaces.A + "blip").FirstOrDefault()
            ?? throw new InvalidCommandException("Target drawing is not a supported picture");
        blip.SetAttributeValue(Namespaces.R + "embed", rId);
        blip.Attribute(Namespaces.R + "link")?.Remove();
        // Remove alternate image payloads (for example SVG extensions) so Office
        // cannot continue rendering the old image instead of the replacement.
        blip.Element(Namespaces.A + "extLst")?.Elements()
            .Where(e => e.Descendants().Attributes().Any(a => a.Name.Namespace == Namespaces.R)).Remove();

        if (command.Width != null || command.Height != null)
        {
            var extent = newDrawing.Descendants(Namespaces.Wp + "extent").FirstOrDefault();
            extent?.SetAttributeValue("cx", widthEmu);
            extent?.SetAttributeValue("cy", heightEmu);
            var pictureExtent = newDrawing.Descendants(Namespaces.A + "xfrm")
                .Select(e => e.Element(Namespaces.A + "ext")).FirstOrDefault(e => e != null);
            pictureExtent?.SetAttributeValue("cx", widthEmu);
            pictureExtent?.SetAttributeValue("cy", heightEmu);
        }
        if (command.Alt != null)
            foreach (var properties in newDrawing.Descendants().Where(e =>
                e.Name == Namespaces.Wp + "docPr" || e.Name.LocalName == "cNvPr"))
                properties.SetAttributeValue("descr", command.Alt);

        var anchor = newDrawing.Element(Namespaces.Wp + "anchor");
        if (anchor != null && command.Position != null)
        {
            // Only the parts given change: a new "from" keeps the picture's offset or alignment, and a new
            // x or y keeps what it is measured from.
            var (horizontal, vertical) = ParsePosition(command.Position, textWidthEmu);
            if (horizontal.IsGiven)
                ApplyAxisPosition(anchor, "positionH", horizontal, "column");
            if (vertical.IsGiven)
                ApplyAxisPosition(anchor, "positionV", vertical, "paragraph");
        }
        if (anchor != null && command.Wrap != null)
        {
            var wrap = anchor.Elements().FirstOrDefault(e => e.Name.Namespace == Namespaces.Wp &&
                e.Name.LocalName.StartsWith("wrap", StringComparison.Ordinal));
            if (wrap == null) throw new InvalidCommandException("Existing floating image has no wrapping element");
            wrap.ReplaceWith(BuildWrapElement(command.Wrap));
            anchor.SetAttributeValue("behindDoc", IsBehindText(command.Wrap) ? "1" : "0");
        }

        // Replace existing drawing. A picture wrapped in mc:AlternateContent is replaced whole: its VML
        // fallback still shows (and references) the old image.
        var existingContent = GetPictureContent(existingDrawing);
        var replacedRelationshipIds = existingContent.DescendantsAndSelf().Attributes()
            .Where(a => a.Name.Namespace == Namespaces.R).Select(a => a.Value).ToHashSet(StringComparer.Ordinal);
        if (oldRId != null) replacedRelationshipIds.Add(oldRId);
        existingContent.ReplaceWith(newDrawing);
        foreach (var replacedRId in replacedRelationshipIds)
        {
            context.Writer.DeleteRelationshipIfUnused(context.Structure, partUri, replacedRId);
        }

        // Mark document as dirty
        context.Writer.MarkDirty(context.Structure, partUri);

        result.ModifiedId = paraId;
        result.Details = $"Replaced image in {paraId}";
        _logger.LogDebug("Replaced image in paragraph {ParaId}", paraId);
    }

    #region Helper Methods

    private const string PictureGraphicUri = "http://schemas.openxmlformats.org/drawingml/2006/picture";

    /// <summary>Maximum accepted image size for files, base64 data, and downloads.</summary>
    internal const long MaxImageBytes = 50L * 1024 * 1024;

    private const int MaxRedirects = 5;
    private static readonly TimeSpan DownloadTimeout = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Returns the picture drawings (a:graphicData of the DrawingML picture type) that belong to the
    /// paragraph itself, excluding drawings nested inside text boxes. With <paramref name="index"/>,
    /// returns only that picture; without it, the paragraph must contain exactly one picture.
    /// </summary>
    private static List<XElement> SelectPictureDrawings(XElement paragraph, string paraId, int? index, string action)
    {
        var pictures = paragraph.Descendants(Namespaces.W + "drawing")
            .Where(d => d.Ancestors(Namespaces.W + "p").FirstOrDefault() == paragraph)
            // The drawing's own graphic (wp:inline|wp:anchor/a:graphic/a:graphicData), not pictures nested in a shape's text box
            .Where(d => d.Elements().Elements(Namespaces.A + "graphic").Elements(Namespaces.A + "graphicData")
                .Any(g => g.Attribute("uri")?.Value == PictureGraphicUri || g.Element(Namespaces.Pic + "pic") != null))
            .ToList();

        if (pictures.Count == 0)
            throw new InvalidCommandException(
                $"No picture found in paragraph {paraId}",
                action == "replace" ? "Use add_image to add a new image" :
                    "Target a paragraph containing a picture; charts, SmartArt, shapes, and text boxes are not images");
        if (index.HasValue)
        {
            if (index < 0 || index >= pictures.Count)
                throw new InvalidCommandException(
                    $"Image index {index} out of range. Paragraph {paraId} has {pictures.Count} picture(s) (0-{pictures.Count - 1})");
            return [pictures[index.Value]];
        }
        if (pictures.Count > 1)
            throw new InvalidCommandException(
                $"Paragraph {paraId} contains {pictures.Count} pictures; specify which one with 'index'",
                $"Use \"index\": 0 to {pictures.Count - 1} (0-based, in document order).");
        return pictures;
    }

    /// <summary>
    /// Gets image data from file, base64, or URL.
    /// Local files must be ordinary local paths (no UNC/device paths or URI schemes other than file:),
    /// URLs must be http/https to public addresses, and all sources are capped at <see cref="MaxImageBytes"/>.
    /// </summary>
    internal (byte[] data, string? format) GetImageData(Command command)
    {
        if (!string.IsNullOrEmpty(command.File))
        {
            var path = ResolveLocalImagePath(command.File);
            var info = new FileInfo(path);
            if (!info.Exists)
            {
                throw new InvalidCommandException(
                    $"Image file not found: {command.File}",
                    "Ensure the file path is correct and accessible");
            }
            if (info.Length > MaxImageBytes)
                throw new InvalidCommandException(
                    $"Image file is too large ({info.Length / (1024 * 1024)} MB); the limit is {MaxImageBytes / (1024 * 1024)} MB");
            var data = System.IO.File.ReadAllBytes(path);
            return (data, ResolveImageFormat(data, command.Format));
        }

        if (!string.IsNullOrEmpty(command.Base64))
        {
            if (command.Base64.Length / 4L * 3 > MaxImageBytes + 3)
                throw new InvalidCommandException(
                    $"Base64 image data is too large; the limit is {MaxImageBytes / (1024 * 1024)} MB");
            try
            {
                var data = Convert.FromBase64String(command.Base64);
                return (data, ResolveImageFormat(data, command.Format));
            }
            catch (FormatException)
            {
                throw new InvalidCommandException(
                    "Invalid base64 image data",
                    "Ensure the base64 string is properly encoded");
            }
        }

        if (!string.IsNullOrEmpty(command.Url))
        {
            byte[] data;
            try
            {
                data = DownloadImage(command.Url);
            }
            catch (InvalidCommandException)
            {
                throw;
            }
            catch (Exception ex) when (ex.InnerException is InvalidCommandException rejected)
            {
                // Raised by the connect-time address check inside HttpClient
                throw rejected;
            }
            catch (Exception ex)
            {
                throw new InvalidCommandException(
                    $"Failed to download image from URL: {ex.Message}",
                    "Ensure the URL is accessible and returns an image");
            }
            return (data, ResolveImageFormat(data, command.Format));
        }

        throw new InvalidCommandException(
            "No image source specified",
            "Provide 'file', 'base64', or 'url' for the image");
    }

    /// <summary>
    /// Validates a user-supplied image path. UNC paths (\\host\share, //host/share) and device paths
    /// (\\?\, \\.\) would make the server contact other machines (for example triggering outbound
    /// SMB/NTLM authentication), so only local paths and host-less file: URIs are accepted.
    /// </summary>
    internal static string ResolveLocalImagePath(string file)
    {
        var path = file.Trim();
        if (Uri.TryCreate(path, UriKind.Absolute, out var uri) && uri.Scheme.Length > 1)
        {
            if (!uri.IsFile || uri.IsUnc || !string.IsNullOrEmpty(uri.Host))
                throw new InvalidCommandException(
                    $"Unsupported image file location: {file}",
                    "Provide a local file path. Use 'url' for http/https images; network shares are not allowed.");
            path = uri.LocalPath;
        }

        if (IsNetworkOrDevicePath(path))
            throw new InvalidCommandException(
                $"Network and device paths are not allowed for images: {file}",
                "Copy the image to a local folder and provide that path.");

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(path);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new InvalidCommandException($"Invalid image file path: {file}");
        }
        if (IsNetworkOrDevicePath(fullPath))
            throw new InvalidCommandException(
                $"Network and device paths are not allowed for images: {file}",
                "Copy the image to a local folder and provide that path.");
        return fullPath;
    }

    private static bool IsNetworkOrDevicePath(string path) =>
        path.StartsWith(@"\\", StringComparison.Ordinal) || path.StartsWith("//", StringComparison.Ordinal) ||
        path.StartsWith(@"\/", StringComparison.Ordinal) || path.StartsWith(@"/\", StringComparison.Ordinal);

    /// <summary>
    /// Downloads an image over http/https with manual, re-validated redirects, a timeout, a size cap,
    /// and connections only to public addresses (checked at connect time, so DNS rebinding cannot
    /// redirect the request to loopback, private, link-local, or cloud metadata endpoints).
    /// </summary>
    private static byte[] DownloadImage(string url)
    {
        var current = ValidateDownloadUri(url);
        using var handler = new System.Net.Http.SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            // Honor the system/environment proxy; the connection to the proxy itself is exempt from the
            // public-address check (corporate proxies are usually private), while every target URL is still
            // resolved and validated by ValidateDownloadUri before each request and redirect.
            UseProxy = true,
            Proxy = System.Net.Http.HttpClient.DefaultProxy,
            UseCookies = false,
            ConnectTimeout = DownloadTimeout,
            ConnectCallback = ConnectToPublicAddressAsync
        };
        using var client = new System.Net.Http.HttpClient(handler) { Timeout = DownloadTimeout };
        using var cancellation = new CancellationTokenSource(DownloadTimeout);

        for (var redirects = 0; ; redirects++)
        {
            using var response = client.GetAsync(current, System.Net.Http.HttpCompletionOption.ResponseHeadersRead,
                cancellation.Token).GetAwaiter().GetResult();
            var status = (int)response.StatusCode;
            if (status is >= 300 and < 400 && response.Headers.Location != null)
            {
                if (redirects >= MaxRedirects)
                    throw new InvalidCommandException($"Image URL redirected more than {MaxRedirects} times");
                var next = response.Headers.Location.IsAbsoluteUri
                    ? response.Headers.Location
                    : new Uri(current, response.Headers.Location);
                current = ValidateDownloadUri(next.ToString());
                continue;
            }

            response.EnsureSuccessStatusCode();
            if (response.Content.Headers.ContentLength > MaxImageBytes)
                throw new InvalidCommandException(
                    $"Image download is too large; the limit is {MaxImageBytes / (1024 * 1024)} MB");

            using var stream = response.Content.ReadAsStreamAsync(cancellation.Token).GetAwaiter().GetResult();
            using var buffer = new MemoryStream();
            var chunk = new byte[81920];
            int read;
            while ((read = stream.ReadAsync(chunk, cancellation.Token).AsTask().GetAwaiter().GetResult()) > 0)
            {
                if (buffer.Length + read > MaxImageBytes)
                    throw new InvalidCommandException(
                        $"Image download is too large; the limit is {MaxImageBytes / (1024 * 1024)} MB");
                buffer.Write(chunk, 0, read);
            }
            return buffer.ToArray();
        }
    }

    /// <summary>Accepts only absolute http/https URLs whose host resolves exclusively to public addresses.</summary>
    internal static Uri ValidateDownloadUri(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            throw new InvalidCommandException(
                $"Unsupported image URL: {url}",
                "Image URLs must be absolute http:// or https:// addresses.");

        System.Net.IPAddress[] addresses;
        try
        {
            addresses = System.Net.IPAddress.TryParse(uri.IdnHost.Trim('[', ']'), out var literal)
                ? [literal]
                : System.Net.Dns.GetHostAddresses(uri.IdnHost);
        }
        catch (System.Net.Sockets.SocketException ex)
        {
            throw new InvalidCommandException($"Could not resolve image URL host '{uri.Host}': {ex.Message}");
        }
        if (addresses.Length == 0 || addresses.Any(a => !IsPublicAddress(a)))
            throw new InvalidCommandException(
                $"Image URL host '{uri.Host}' resolves to a local, private, or reserved network address",
                "Only images on public internet hosts can be downloaded; save the image locally and use 'file'.");
        return uri;
    }

    private static async ValueTask<Stream> ConnectToPublicAddressAsync(
        System.Net.Http.SocketsHttpConnectionContext context, CancellationToken cancellationToken)
    {
        var host = context.DnsEndPoint.Host;
        var addresses = System.Net.IPAddress.TryParse(host.Trim('[', ']'), out var literal)
            ? [literal]
            : await System.Net.Dns.GetHostAddressesAsync(host, cancellationToken).ConfigureAwait(false);
        if (addresses.Length == 0 ||
            (!IsConfiguredProxyEndpoint(context) && addresses.Any(a => !IsPublicAddress(a))))
            throw new InvalidCommandException(
                $"Image URL host '{host}' resolves to a local, private, or reserved network address");

        var socket = new System.Net.Sockets.Socket(System.Net.Sockets.SocketType.Stream, System.Net.Sockets.ProtocolType.Tcp)
        {
            NoDelay = true
        };
        try
        {
            await socket.ConnectAsync(addresses, context.DnsEndPoint.Port, cancellationToken).ConfigureAwait(false);
            return new System.Net.Sockets.NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    /// <summary>True when this connection goes to the proxy configured for the request's URL.</summary>
    private static bool IsConfiguredProxyEndpoint(System.Net.Http.SocketsHttpConnectionContext context)
    {
        var requestUri = context.InitialRequestMessage.RequestUri;
        var proxy = System.Net.Http.HttpClient.DefaultProxy;
        if (requestUri == null || proxy.IsBypassed(requestUri)) return false;
        var proxyUri = proxy.GetProxy(requestUri);
        return proxyUri != null && proxyUri != requestUri &&
               string.Equals(proxyUri.IdnHost, context.DnsEndPoint.Host, StringComparison.OrdinalIgnoreCase) &&
               proxyUri.Port == context.DnsEndPoint.Port;
    }

    /// <summary>
    /// True for globally routable unicast addresses. Rejects loopback, unspecified, private (RFC 1918),
    /// carrier-grade NAT, link-local (including 169.254.169.254 cloud metadata), multicast, reserved,
    /// documentation ranges, IPv6 unique-local/site-local/link-local, and IPv4 embedded in IPv6
    /// (mapped, compatible, 6to4, NAT64) whose IPv4 address is not public.
    /// </summary>
    internal static bool IsPublicAddress(System.Net.IPAddress address)
    {
        if (address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6)
        {
            if (address.IsIPv4MappedToIPv6) return IsPublicAddress(address.MapToIPv4());
            var bytes = address.GetAddressBytes();
            if (System.Net.IPAddress.IsLoopback(address) || address.Equals(System.Net.IPAddress.IPv6None) ||
                address.IsIPv6LinkLocal || address.IsIPv6SiteLocal || address.IsIPv6Multicast)
                return false;
            if ((bytes[0] & 0xFE) == 0xFC) return false; // fc00::/7 unique local
            if (bytes.Take(12).All(b => b == 0)) // ::/96 IPv4-compatible (and ::, ::1)
                return bytes.Skip(12).Any(b => b != 0) && IsPublicAddress(new System.Net.IPAddress(bytes[12..16]));
            if (bytes[0] == 0x20 && bytes[1] == 0x02) // 2002::/16 6to4
                return IsPublicAddress(new System.Net.IPAddress(bytes[2..6]));
            if (bytes[0] == 0x00 && bytes[1] == 0x64 && bytes[2] == 0xFF && bytes[3] == 0x9B) // 64:ff9b::/96 NAT64
                return IsPublicAddress(new System.Net.IPAddress(bytes[12..16]));
            if (bytes[0] == 0x20 && bytes[1] == 0x01 && bytes[2] == 0x0D && bytes[3] == 0xB8) // 2001:db8::/32 documentation
                return false;
            return (bytes[0] & 0xE0) == 0x20; // only 2000::/3 is global unicast
        }

        if (address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork) return false;
        var b = address.GetAddressBytes();
        return !(b[0] == 0 ||                                   // 0.0.0.0/8
                 b[0] == 10 ||                                  // 10.0.0.0/8
                 b[0] == 127 ||                                 // loopback
                 (b[0] == 100 && b[1] >= 64 && b[1] <= 127) ||  // 100.64.0.0/10 carrier-grade NAT
                 (b[0] == 169 && b[1] == 254) ||                // link-local incl. cloud metadata
                 (b[0] == 172 && b[1] >= 16 && b[1] <= 31) ||   // 172.16.0.0/12
                 (b[0] == 192 && b[1] == 0 && b[2] == 0) ||     // 192.0.0.0/24 protocol assignments
                 (b[0] == 192 && b[1] == 0 && b[2] == 2) ||     // TEST-NET-1
                 (b[0] == 192 && b[1] == 168) ||                // 192.168.0.0/16
                 (b[0] == 198 && (b[1] == 18 || b[1] == 19)) || // benchmarking
                 (b[0] == 198 && b[1] == 51 && b[2] == 100) ||  // TEST-NET-2
                 (b[0] == 203 && b[1] == 0 && b[2] == 113) ||   // TEST-NET-3
                 b[0] >= 224);                                  // multicast, reserved, broadcast
    }

    /// <summary>
    /// What "100%" means for a picture size or offset, in EMUs: the text width of the body section that
    /// holds <paramref name="near"/> (the page width less its margins, or one column of a multi-column
    /// section). Content outside the body, such as a header, uses the final section.
    /// </summary>
    internal static int TextWidthEmu(CommandContext context, XElement? near) =>
        Table.TableHelpers.GetTextWidth(context.Reader.GetBody(context.Structure), near) *
        (EmuPerInch / WordUnits.TwipsPerInch);

    /// <summary>
    /// Calculates image dimensions in EMUs.
    /// </summary>
    internal (int width, int height) CalculateSize(Command command, byte[] imageData, int textWidthEmu)
    {
        // Parse specified dimensions
        int? widthEmu = command.Width != null ? ToEmu(command.Width, textWidthEmu) : null;
        int? heightEmu = command.Height != null ? ToEmu(command.Height, textWidthEmu) : null;

        if (widthEmu.HasValue && heightEmu.HasValue)
        {
            return ValidateDimensions(widthEmu.Value, heightEmu.Value);
        }

        // Get native image dimensions
        var (nativeWidth, nativeHeight) = GetNativeSize(imageData) ?? throw new InvalidCommandException(
            "Cannot determine the image's native size from its header",
            "Specify both width and height (for example \"width\": \"2in\", \"height\": \"1.5in\").");

        if (widthEmu.HasValue && !heightEmu.HasValue)
        {
            // Scale height proportionally
            var scale = (double)widthEmu.Value / nativeWidth;
            return ValidateDimensions(widthEmu.Value, nativeHeight * scale);
        }

        if (!widthEmu.HasValue && heightEmu.HasValue)
        {
            // Scale width proportionally
            var scale = (double)heightEmu.Value / nativeHeight;
            return ValidateDimensions(nativeWidth * scale, heightEmu.Value);
        }

        // Use native size
        return ValidateDimensions(nativeWidth, nativeHeight);

        static (int width, int height) ValidateDimensions(double width, double height)
        {
            if (!double.IsFinite(width) || !double.IsFinite(height) || width < 1 || height < 1 ||
                width > int.MaxValue || height > int.MaxValue)
                throw new InvalidCommandException("Image dimensions must be positive and within the supported size range");
            return ((int)width, (int)height);
        }
    }

    /// <summary>
    /// Converts a size string to EMUs.
    /// </summary>
    /// <remarks>
    /// Sizes use the shared length syntax (WordUnits.ParseLengthInTwips: in, cm, mm, pt, px, or a whole
    /// number of twips), plus "N%" of <paramref name="textWidthEmu"/>: the text width of the section the
    /// picture is placed in (see <see cref="TextWidthEmu"/>).
    /// </remarks>
    private int ToEmu(string size, int textWidthEmu)
    {
        var text = size.Trim();
        double emu;
        if (text.EndsWith('%'))
        {
            if (!System.Text.RegularExpressions.Regex.IsMatch(text, @"^[+-]?(?:\d+(?:\.\d*)?|\.\d+)%$") ||
                !WordUnits.TryParseNumber(text[..^1], out var percent))
                throw new InvalidCommandException($"Invalid image size '{size}'", $"Use {WordUnits.LengthSyntax} Or a percentage such as '50%'.");
            emu = percent * textWidthEmu / 100.0;
        }
        else
        {
            emu = WordUnits.ParseLengthInTwips(text, "image size") * (EmuPerInch / (double)WordUnits.TwipsPerInch);
        }

        if (double.IsFinite(emu) && emu >= int.MinValue && emu <= int.MaxValue)
            return (int)Math.Round(emu, MidpointRounding.AwayFromZero);

        throw new InvalidCommandException($"Image size '{size}' is out of range", $"Use {WordUnits.LengthSyntax}");
    }

    /// <summary>
    /// One axis of a floating picture's position (wp:positionH or wp:positionV): what it is measured from
    /// (OOXML relativeFrom), and either an offset in EMUs or an alignment. Null parts were not given.
    /// </summary>
    internal sealed record AxisPosition(string? From, int? Offset, string? Align)
    {
        public bool IsGiven => From != null || Offset != null || Align != null;
    }

    // What each axis can be measured from, as Word's Layout > Position dialog offers it, keyed by the
    // option spelling (snake_case, or the OOXML camelCase) and mapped to the OOXML relativeFrom value.
    private static readonly Dictionary<string, string> HorizontalFrom = new(StringComparer.OrdinalIgnoreCase)
    {
        ["page"] = "page", ["margin"] = "margin", ["column"] = "column", ["character"] = "character",
        ["left_margin"] = "leftMargin", ["leftMargin"] = "leftMargin",
        ["right_margin"] = "rightMargin", ["rightMargin"] = "rightMargin",
        ["inside_margin"] = "insideMargin", ["insideMargin"] = "insideMargin",
        ["outside_margin"] = "outsideMargin", ["outsideMargin"] = "outsideMargin",
    };

    private static readonly Dictionary<string, string> VerticalFrom = new(StringComparer.OrdinalIgnoreCase)
    {
        ["page"] = "page", ["margin"] = "margin", ["paragraph"] = "paragraph", ["line"] = "line",
        ["top_margin"] = "topMargin", ["topMargin"] = "topMargin",
        ["bottom_margin"] = "bottomMargin", ["bottomMargin"] = "bottomMargin",
        ["inside_margin"] = "insideMargin", ["insideMargin"] = "insideMargin",
        ["outside_margin"] = "outsideMargin", ["outsideMargin"] = "outsideMargin",
    };

    private static readonly string[] HorizontalAlignments = ["left", "center", "right", "inside", "outside"];
    private static readonly string[] VerticalAlignments = ["top", "center", "bottom", "inside", "outside"];

    /// <summary>
    /// Parses a floating picture's <c>position</c>: <c>x</c>/<c>y</c> are offsets (any length, negative allowed)
    /// or alignments (x: left, center, right, inside, outside; y: top, center, bottom, inside, outside), and
    /// <c>from</c> (both axes), <c>x_from</c>, <c>y_from</c> say what they are measured from. Parts not given
    /// are null: a new picture defaults to 0 from the column and paragraph, and a replaced one keeps its own.
    /// </summary>
    private (AxisPosition Horizontal, AxisPosition Vertical) ParsePosition(object? position, int textWidthEmu)
    {
        var none = new AxisPosition(null, null, null);
        if (position is not System.Text.Json.JsonElement json)
            return (none, none);

        CommandHelpers.RequireKnownKeys(json, "position", "x", "y", "from", "x_from", "y_from");
        string? Text(string key) => json.TryGetProperty(key, out var value) ? CommandHelpers.JsonText(value) ?? "" : null;

        var from = Text("from");
        var xFrom = Text("x_from");
        var yFrom = Text("y_from");
        if (from != null && (xFrom != null || yFrom != null))
            throw new InvalidCommandException("position 'from' sets both axes and cannot be combined with 'x_from' or 'y_from'",
                "Use 'from' alone, or 'x_from' and 'y_from'.");
        if (from != null && !(HorizontalFrom.ContainsKey(from) && VerticalFrom.ContainsKey(from)))
            throw new InvalidCommandException($"position 'from' '{from}' does not apply to both axes",
                "'from' accepts page, margin, inside_margin, or outside_margin; use 'x_from' (column, character, " +
                "left_margin, right_margin, ...) and 'y_from' (paragraph, line, top_margin, bottom_margin, ...) for the others.");

        return (ParseAxis(Text("x"), from ?? xFrom, HorizontalFrom, HorizontalAlignments, "x", textWidthEmu),
            ParseAxis(Text("y"), from ?? yFrom, VerticalFrom, VerticalAlignments, "y", textWidthEmu));
    }

    private AxisPosition ParseAxis(string? value, string? from, Dictionary<string, string> froms, string[] alignments, string axis, int textWidthEmu)
    {
        string? relativeFrom = null;
        if (from != null && !froms.TryGetValue(from, out relativeFrom))
            throw new InvalidCommandException($"Invalid position {axis}_from '{from}'",
                $"Valid values: {string.Join(", ", froms.Keys.Where(key => !key.Any(char.IsUpper)))}");
        if (value == null)
            return new AxisPosition(relativeFrom, null, null);

        var align = alignments.FirstOrDefault(a => a.Equals(value.Trim(), StringComparison.OrdinalIgnoreCase));
        if (align != null)
            return new AxisPosition(relativeFrom, null, align);
        if (value.Trim().Length > 0 && char.IsLetter(value.Trim()[0]))
            throw new InvalidCommandException($"Invalid position {axis} '{value}'",
                $"Use a length ({WordUnits.LengthSyntax}) or an alignment: {string.Join(", ", alignments)}");
        return new AxisPosition(relativeFrom, ToEmu(value, textWidthEmu), null);
    }

    /// <summary>Writes one axis of a floating picture's position, keeping the parts the command does not set.</summary>
    private static void ApplyAxisPosition(XElement anchor, string axisElement, AxisPosition position, string defaultFrom)
    {
        var element = anchor.Element(Namespaces.Wp + axisElement);
        if (element == null)
            throw new InvalidCommandException("Existing floating image has no position element");
        element.SetAttributeValue("relativeFrom", position.From ?? element.Attribute("relativeFrom")?.Value ?? defaultFrom);
        if (position.Align != null)
            element.ReplaceNodes(new XElement(Namespaces.Wp + "align", position.Align));
        else if (position.Offset != null)
            element.ReplaceNodes(new XElement(Namespaces.Wp + "posOffset", position.Offset.Value));
        else if (!element.HasElements)
            element.Add(new XElement(Namespaces.Wp + "posOffset", 0));
    }

    /// <summary>
    /// Gets native image dimensions in EMUs from the image header, at the resolution Word uses
    /// (see <see cref="ImageHeader"/>). Null when the header cannot be read.
    /// </summary>
    private static (int width, int height)? GetNativeSize(byte[] imageData) => ImageHeader.GetNativeSizeEmu(imageData);

    /// <summary>
    /// Determines file extension from image data.
    /// </summary>
    private string DetermineExtension(byte[] imageData)
    {
        if (imageData.Length >= 4)
        {
            // PNG
            if (imageData[0] == 0x89 && imageData[1] == 0x50 && imageData[2] == 0x4E && imageData[3] == 0x47)
                return "png";

            // JPEG
            if (imageData[0] == 0xFF && imageData[1] == 0xD8 && imageData[2] == 0xFF)
                return "jpeg";

            // GIF
            if (imageData[0] == 0x47 && imageData[1] == 0x49 && imageData[2] == 0x46)
                return "gif";

            // BMP
            if (imageData[0] == 0x42 && imageData[1] == 0x4D)
                return "bmp";

            // TIFF (little-endian)
            if (imageData[0] == 0x49 && imageData[1] == 0x49 && imageData[2] == 0x2A && imageData[3] == 0x00)
                return "tiff";

            // TIFF (big-endian)
            if (imageData[0] == 0x4D && imageData[1] == 0x4D && imageData[2] == 0x00 && imageData[3] == 0x2A)
                return "tiff";

            // WebP
            if (imageData.Length >= 12 && 
                imageData[0] == 0x52 && imageData[1] == 0x49 && imageData[2] == 0x46 && imageData[3] == 0x46 &&
                imageData[8] == 0x57 && imageData[9] == 0x45 && imageData[10] == 0x42 && imageData[11] == 0x50)
                return "webp";
        }

        throw new InvalidCommandException(
            "Image data is not a supported PNG, JPEG, GIF, BMP, TIFF, or WebP image");
    }

    private string ResolveImageFormat(byte[] data, string? requestedFormat)
    {
        var detectedFormat = DetermineExtension(data);
        if (string.IsNullOrWhiteSpace(requestedFormat))
        {
            return detectedFormat;
        }

        var normalizedRequested = requestedFormat.Trim().TrimStart('.').ToLowerInvariant();
        var requestedFamily = normalizedRequested is "jpg" or "jpeg" ? "jpeg" : normalizedRequested;
        var detectedFamily = detectedFormat is "jpg" or "jpeg" ? "jpeg" : detectedFormat;
        if (!string.Equals(requestedFamily, detectedFamily, StringComparison.Ordinal))
        {
            throw new InvalidCommandException(
                $"Image format '{requestedFormat}' does not match the supplied {detectedFormat} data");
        }

        return normalizedRequested;
    }

    /// <summary>
    /// Builds an inline image drawing element.
    /// </summary>
    private XElement BuildInlineImage(string rId, int widthEmu, int heightEmu, int docPrId, int picId, Command command)
    {
        var name = command.Alt ?? $"Picture {docPrId}";
        var description = command.Alt ?? "";

        return new XElement(Namespaces.W + "drawing",
            new XElement(Namespaces.Wp + "inline",
                new XAttribute("distT", "0"),
                new XAttribute("distB", "0"),
                new XAttribute("distL", "0"),
                new XAttribute("distR", "0"),
                new XElement(Namespaces.Wp + "extent",
                    new XAttribute("cx", widthEmu.ToString()),
                    new XAttribute("cy", heightEmu.ToString())),
                new XElement(Namespaces.Wp + "effectExtent",
                    new XAttribute("l", "0"),
                    new XAttribute("t", "0"),
                    new XAttribute("r", "0"),
                    new XAttribute("b", "0")),
                new XElement(Namespaces.Wp + "docPr",
                    new XAttribute("id", docPrId.ToString()),
                    new XAttribute("name", name),
                    new XAttribute("descr", description)),
                new XElement(Namespaces.Wp + "cNvGraphicFramePr",
                    new XElement(Namespaces.A + "graphicFrameLocks",
                        new XAttribute("noChangeAspect", "1"))),
                new XElement(Namespaces.A + "graphic",
                    new XElement(Namespaces.A + "graphicData",
                        new XAttribute("uri", "http://schemas.openxmlformats.org/drawingml/2006/picture"),
                        BuildPicture(rId, widthEmu, heightEmu, picId, name)))));
    }

    /// <summary>
    /// Builds a floating (anchored) image drawing element.
    /// </summary>
    internal XElement BuildFloatingImage(string rId, int widthEmu, int heightEmu, int docPrId, int picId, Command command, int textWidthEmu)
    {
        var name = command.Alt ?? $"Picture {docPrId}";
        var description = command.Alt ?? "";
        var wrapType = command.Wrap ?? "square";
        var wrapElement = BuildWrapElement(wrapType); // validates the wrap value

        // Parse position if provided
        var (horizontal, vertical) = ParsePosition(command.Position, textWidthEmu);

        var anchor = new XElement(Namespaces.Wp + "anchor",
            new XAttribute("distT", "0"),
            new XAttribute("distB", "0"),
            new XAttribute("distL", "114300"),
            new XAttribute("distR", "114300"),
            new XAttribute("simplePos", "0"),
            new XAttribute("relativeHeight", "251658240"),
            new XAttribute("behindDoc", IsBehindText(wrapType) ? "1" : "0"),
            new XAttribute("locked", "0"),
            new XAttribute("layoutInCell", "1"),
            new XAttribute("allowOverlap", "1"),
            new XElement(Namespaces.Wp + "simplePos",
                new XAttribute("x", "0"),
                new XAttribute("y", "0")),
            new XElement(Namespaces.Wp + "positionH", new XAttribute("relativeFrom", "column")),
            new XElement(Namespaces.Wp + "positionV", new XAttribute("relativeFrom", "paragraph")),
            new XElement(Namespaces.Wp + "extent",
                new XAttribute("cx", widthEmu.ToString()),
                new XAttribute("cy", heightEmu.ToString())),
            new XElement(Namespaces.Wp + "effectExtent",
                new XAttribute("l", "0"),
                new XAttribute("t", "0"),
                new XAttribute("r", "0"),
                new XAttribute("b", "0")));

        ApplyAxisPosition(anchor, "positionH", horizontal, "column");
        ApplyAxisPosition(anchor, "positionV", vertical, "paragraph");

        // Add wrap element based on type
        anchor.Add(wrapElement);

        // Add docPr
        anchor.Add(new XElement(Namespaces.Wp + "docPr",
            new XAttribute("id", docPrId.ToString()),
            new XAttribute("name", name),
            new XAttribute("descr", description)));

        // Add cNvGraphicFramePr
        anchor.Add(new XElement(Namespaces.Wp + "cNvGraphicFramePr",
            new XElement(Namespaces.A + "graphicFrameLocks",
                new XAttribute("noChangeAspect", "1"))));

        // Add graphic
        anchor.Add(new XElement(Namespaces.A + "graphic",
            new XElement(Namespaces.A + "graphicData",
                new XAttribute("uri", "http://schemas.openxmlformats.org/drawingml/2006/picture"),
                BuildPicture(rId, widthEmu, heightEmu, picId, name))));

        return new XElement(Namespaces.W + "drawing", anchor);
    }

    /// <summary>
    /// Builds the wrap element for floating images.
    /// </summary>
    private static XElement BuildWrapElement(string wrapType)
    {
        return wrapType.Trim().ToLowerInvariant() switch
        {
            "square" => new XElement(Namespaces.Wp + "wrapSquare",
                new XAttribute("wrapText", "bothSides")),
            "tight" => new XElement(Namespaces.Wp + "wrapTight",
                new XAttribute("wrapText", "bothSides")),
            "through" => new XElement(Namespaces.Wp + "wrapThrough",
                new XAttribute("wrapText", "bothSides")),
            "topbottom" or "topandbottom" => new XElement(Namespaces.Wp + "wrapTopAndBottom"),
            "behind" or "behindtext" => new XElement(Namespaces.Wp + "wrapNone"),
            "front" or "infrontoftext" => new XElement(Namespaces.Wp + "wrapNone"),
            "none" => new XElement(Namespaces.Wp + "wrapNone"),
            _ => throw new InvalidCommandException($"Invalid wrap '{wrapType}'",
                "Use square, tight, through, topAndBottom, behindText (behind), inFrontOfText (front), or none.")
        };
    }

    /// <summary>True for wrap values that place the image behind the text (case-insensitive).</summary>
    private static bool IsBehindText(string wrapType) =>
        wrapType.Trim().ToLowerInvariant() is "behind" or "behindtext";

    /// <summary>
    /// Builds the picture element (shared by inline and floating).
    /// </summary>
    private XElement BuildPicture(string rId, int widthEmu, int heightEmu, int picId, string name)
    {
        return new XElement(Namespaces.Pic + "pic",
            new XElement(Namespaces.Pic + "nvPicPr",
                new XElement(Namespaces.Pic + "cNvPr",
                    new XAttribute("id", picId.ToString()),
                    new XAttribute("name", name)),
                new XElement(Namespaces.Pic + "cNvPicPr")),
            new XElement(Namespaces.Pic + "blipFill",
                new XElement(Namespaces.A + "blip",
                    new XAttribute(Namespaces.R + "embed", rId)),
                new XElement(Namespaces.A + "stretch",
                    new XElement(Namespaces.A + "fillRect"))),
            new XElement(Namespaces.Pic + "spPr",
                new XElement(Namespaces.A + "xfrm",
                    new XElement(Namespaces.A + "off",
                        new XAttribute("x", "0"),
                        new XAttribute("y", "0")),
                    new XElement(Namespaces.A + "ext",
                        new XAttribute("cx", widthEmu.ToString()),
                        new XAttribute("cy", heightEmu.ToString()))),
                new XElement(Namespaces.A + "prstGeom",
                    new XAttribute("prst", "rect"),
                    new XElement(Namespaces.A + "avLst"))));
    }

    #endregion
}
