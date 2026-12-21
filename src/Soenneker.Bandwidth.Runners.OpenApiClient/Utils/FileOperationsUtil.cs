using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.OpenApi;
using Soenneker.Bandwidth.Runners.OpenApiClient.Utils.Abstract;
using Soenneker.Extensions.String;
using Soenneker.Extensions.ValueTask;
using Soenneker.Kiota.Util.Abstract;
using Soenneker.Git.Util.Abstract;
using Soenneker.OpenApi.Fixer;
using Soenneker.OpenApi.Fixer.Abstract;
using Soenneker.OpenApi.Merger.Abstract;
using Soenneker.Utils.Directory.Abstract;
using Soenneker.Utils.Dotnet.Abstract;
using Soenneker.Utils.Environment;
using Soenneker.Utils.File.Abstract;
using Soenneker.Utils.File.Download.Abstract;
using Soenneker.Utils.Process.Abstract;
using Soenneker.Utils.Yaml.Abstract;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace Soenneker.Bandwidth.Runners.OpenApiClient.Utils;

///<inheritdoc cref="IFileOperationsUtil"/>
public sealed class FileOperationsUtil : IFileOperationsUtil
{
    private static readonly Action<ILogger, string, Exception?> _fileDeleted =
        LoggerMessage.Define<string>(LogLevel.Information, default, "Deleted file: {FilePath}");
    private static readonly Action<ILogger, string, Exception?> _directoryDeleted =
        LoggerMessage.Define<string>(LogLevel.Information, default, "Deleted empty directory: {DirectoryPath}");

    private readonly ILogger<FileOperationsUtil> _logger;
    private readonly IConfiguration _configuration;
    private readonly IGitUtil _gitUtil;
    private readonly IDotnetUtil _dotnetUtil;
    private readonly IProcessUtil _processUtil;
    private readonly IKiotaUtil _kiotaUtil;
    private readonly IFileDownloadUtil _fileDownloadUtil;
    private readonly IFileUtil _fileUtil;
    private readonly IDirectoryUtil _directoryUtil;
    private readonly IBandwidthOpenApiCrawler _bandwidthOpenApiCrawler;
    private readonly IOpenApiMerger _openApiMerger;
    private readonly IYamlUtil _yamlUtil;
    private readonly IOpenApiFixer _openApiFixer;

    public FileOperationsUtil(ILogger<FileOperationsUtil> logger, IConfiguration configuration, IGitUtil gitUtil, IDotnetUtil dotnetUtil,
        IProcessUtil processUtil, IFileDownloadUtil fileDownloadUtil, IFileUtil fileUtil, IDirectoryUtil directoryUtil,
        IBandwidthOpenApiCrawler bandwidthOpenApiCrawler, IOpenApiMerger openApiMerger, IYamlUtil yamlUtil, IKiotaUtil kiotaUtil, IOpenApiFixer openApiFixer)
    {
        _logger = logger;
        _configuration = configuration;
        _gitUtil = gitUtil;
        _dotnetUtil = dotnetUtil;
        _processUtil = processUtil;
        _kiotaUtil = kiotaUtil;
        _fileDownloadUtil = fileDownloadUtil;
        _fileUtil = fileUtil;
        _directoryUtil = directoryUtil;
        _bandwidthOpenApiCrawler = bandwidthOpenApiCrawler;
        _openApiMerger = openApiMerger;
        _yamlUtil = yamlUtil;
        _openApiFixer = openApiFixer;
    }

    public async ValueTask Process(CancellationToken cancellationToken = default)
    {
        string gitDirectory = await _gitUtil.CloneToTempDirectory($"https://github.com/soenneker/{Constants.Library.ToLowerInvariantFast()}",
            cancellationToken: cancellationToken);

        string openApiFilePath = Path.Combine(gitDirectory, "openapi.json");
        string downloadedOpenApiDirectory = Path.Combine(gitDirectory, "openapi");
        string downloadedJsonOpenApiDirectory = Path.Combine(gitDirectory, "openapi-json");

        await _fileUtil.DeleteIfExists(openApiFilePath, cancellationToken: cancellationToken);
        await _directoryUtil.Create(downloadedOpenApiDirectory, false, cancellationToken);
        await _directoryUtil.Create(downloadedJsonOpenApiDirectory, false, cancellationToken);

        await _fileUtil.DeleteAll(downloadedOpenApiDirectory, true, cancellationToken);
        await _fileUtil.DeleteAll(downloadedJsonOpenApiDirectory, true, cancellationToken);

        List<string> openApiDocumentUris = await GetOpenApiDocumentUris(cancellationToken).ConfigureAwait(false);
        List<string> downloadedFilePaths = await _fileDownloadUtil
                                                 .DownloadMultiple(downloadedOpenApiDirectory, openApiDocumentUris, 4, cancellationToken: cancellationToken)
                                                 .ConfigureAwait(false);

        if (downloadedFilePaths.Count == 0)
            throw new InvalidOperationException("No Bandwidth OpenAPI documents were downloaded.");

        List<string> jsonFilePaths =
            await ConvertDownloadedOpenApiFilesToJson(downloadedOpenApiDirectory, downloadedJsonOpenApiDirectory, downloadedFilePaths, cancellationToken)
                .ConfigureAwait(false);

        // Product Settings references schemas from the legacy Numbers specification, which is not linked by the API index.
        string? productSettingsUrl = openApiDocumentUris.FirstOrDefault(url =>
            Path.GetFileName(new Uri(url).AbsolutePath).Equals("product-settings.yml", StringComparison.OrdinalIgnoreCase));
        if (productSettingsUrl != null)
        {
            string dependencyUrl = new Uri(new Uri(productSettingsUrl), "numbers.yml").AbsoluteUri;
            string dependencyPath = Path.Combine(downloadedOpenApiDirectory, "numbers.yml");
            string? downloadedDependency = await _fileDownloadUtil.Download(dependencyUrl, dependencyPath,
                fileExtension: ".yml", cancellationToken: cancellationToken);
            if (downloadedDependency == null)
                throw new InvalidOperationException($"Bandwidth schema dependency download failed: {dependencyUrl}");
            await _yamlUtil.SaveAsJson(downloadedDependency, Path.Combine(downloadedJsonOpenApiDirectory, "numbers.yml"), true, cancellationToken);
        }

        string fixedSourceDirectory = await _directoryUtil.CreateTempDirectory(cancellationToken);
        foreach (string jsonFilePath in jsonFilePaths)
        {
            await RepairPortInSubscriberSchema(jsonFilePath, cancellationToken);
            string relativePath = Path.GetRelativePath(downloadedJsonOpenApiDirectory, jsonFilePath);
            string fixedSourcePath = Path.Combine(fixedSourceDirectory, Path.ChangeExtension(relativePath, ".json"));
            await _directoryUtil.Create(Path.GetDirectoryName(fixedSourcePath)!, false, cancellationToken);
            await _openApiFixer.Fix(jsonFilePath, fixedSourcePath, cancellationToken).NoSync();
        }

        _logger.LogInformation(
            "Downloaded {DownloadCount} Bandwidth OpenAPI documents and converted {JsonCount} documents to JSON. Merging into a single OpenAPI document...",
            downloadedFilePaths.Count, jsonFilePaths.Count);

        OpenApiDocument mergedOpenApiDocument = await _openApiMerger.MergeDirectory(fixedSourceDirectory, cancellationToken).ConfigureAwait(false);
        string mergedOpenApiJson = _openApiMerger.ToJson(mergedOpenApiDocument);

        await _fileUtil.Write(openApiFilePath, mergedOpenApiJson, true, cancellationToken).ConfigureAwait(false);

        string fixedFilePath = Path.Combine(gitDirectory, "fixed.json");

        await _openApiFixer.Fix(openApiFilePath, fixedFilePath, cancellationToken);

        await _kiotaUtil.EnsureInstalled(cancellationToken);

        string srcDirectory = Path.Combine(gitDirectory, "src", Constants.Library);

        await DeleteAllExceptCsproj(srcDirectory, cancellationToken);

        await _kiotaUtil.Generate(fixedFilePath, "BandwidthOpenApiClient", Constants.Library, gitDirectory, cancellationToken).NoSync();
        await _openApiFixer.SanitizeGeneratedEnumMembers(srcDirectory, cancellationToken).NoSync();

        await BuildAndPush(gitDirectory, cancellationToken).NoSync();
    }

    private async ValueTask RepairPortInSubscriberSchema(string path, CancellationToken cancellationToken)
    {
        JsonNode? document;
        await using (FileStream stream = _fileUtil.OpenRead(path, log: false))
        {
            int first = stream.ReadByte();
            stream.Position = 0;
            // Preserve BOM-aware decoding for UTF-16 and UTF-32 downloads.
            document = first is 0xff or 0xfe or 0
                ? JsonNode.Parse(await _fileUtil.Read(path, cancellationToken: cancellationToken))
                : await JsonNode.ParseAsync(stream, cancellationToken: cancellationToken);
        }

        if (document?["components"]?["schemas"]?["subscriber"] is not JsonObject subscriber ||
            subscriber["properties"] is not JsonObject properties ||
            properties["type"] is not JsonValue value || !value.TryGetValue(out string? type) || type != "object" ||
            subscriber["type"]?.GetValue<string>() != "object")
            return;

        // The upstream port-in schema duplicates its type inside properties as a scalar, which crashes the OpenAPI reader.
        properties.Remove("type");
        await _fileUtil.Write(path, document.ToJsonString(), cancellationToken: cancellationToken);
        _logger.LogInformation("Removed misplaced subscriber type from {Path}", path);
    }

    private async ValueTask<List<string>> GetOpenApiDocumentUris(CancellationToken cancellationToken)
    {
        string? configuredOpenApiDocumentUrl = _configuration["Bandwidth:ClientGenerationUrl"];

        if (!configuredOpenApiDocumentUrl.IsNullOrWhiteSpace())
        {
            _logger.LogInformation("Using configured Bandwidth OpenAPI document URL: {OpenApiDocumentUrl}", configuredOpenApiDocumentUrl);
            return [configuredOpenApiDocumentUrl!];
        }

        List<string> discoveredOpenApiLinks = await _bandwidthOpenApiCrawler.GetOpenApiLinks(cancellationToken).ConfigureAwait(false);

        if (discoveredOpenApiLinks.Count > 0)
        {
            _logger.LogInformation("Discovered {Count} Bandwidth OpenAPI document URLs.", discoveredOpenApiLinks.Count);
            return discoveredOpenApiLinks;
        }

        throw new InvalidOperationException(
            "Could not discover any Bandwidth OpenAPI spec files. The Bandwidth docs crawl may have returned no API/spec links, or Bandwidth:ClientGenerationUrl may need to be configured.");
    }

    private async ValueTask<List<string>> ConvertDownloadedOpenApiFilesToJson(string sourceDirectory, string targetDirectory, List<string> downloadedFilePaths,
        CancellationToken cancellationToken)
    {
        var convertedFilePaths = new List<string>(downloadedFilePaths.Count);

        foreach (string downloadedFilePath in downloadedFilePaths)
        {
            cancellationToken.ThrowIfCancellationRequested();

            string relativePath = Path.GetRelativePath(sourceDirectory, downloadedFilePath);
            // Keep dependency filenames until the fixer has bundled their external references.
            string targetJsonPath = Path.Combine(targetDirectory, relativePath);
            string? targetJsonDirectory = Path.GetDirectoryName(targetJsonPath);

            if (!string.IsNullOrWhiteSpace(targetJsonDirectory))
                await _directoryUtil.Create(targetJsonDirectory, false, cancellationToken).ConfigureAwait(false);

            string extension = Path.GetExtension(downloadedFilePath);

            if (extension.Equals(".yml", StringComparison.OrdinalIgnoreCase) || extension.Equals(".yaml", StringComparison.OrdinalIgnoreCase))
            {
                await _yamlUtil.SaveAsJson(downloadedFilePath, targetJsonPath, true, cancellationToken).ConfigureAwait(false);
                convertedFilePaths.Add(targetJsonPath);
                continue;
            }

            if (extension.Equals(".json", StringComparison.OrdinalIgnoreCase))
            {
                await _fileUtil.Copy(downloadedFilePath, targetJsonPath, true, cancellationToken).ConfigureAwait(false);
                convertedFilePaths.Add(targetJsonPath);
                continue;
            }

            _logger.LogWarning("Skipping unsupported OpenAPI file extension for '{FilePath}'", downloadedFilePath);
        }

        if (convertedFilePaths.Count == 0)
            throw new InvalidOperationException("No Bandwidth OpenAPI documents were converted to JSON.");

        return convertedFilePaths;
    }


    /// <summary>
    /// Deletes all except csproj.
    /// </summary>
    /// <param name="directoryPath">The directory path.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A task that represents the asynchronous operation.</returns>
    public async ValueTask DeleteAllExceptCsproj(string directoryPath, CancellationToken cancellationToken = default)
    {
        if (!(await _directoryUtil.Exists(directoryPath, cancellationToken)))
        {
            _logger.LogWarning("Directory does not exist: {DirectoryPath}", directoryPath);
            return;
        }

        try
        {
            // Delete all files except .csproj
            List<string> files = await _directoryUtil.GetFilesByExtension(directoryPath, "", true, cancellationToken);
            foreach (string file in files)
            {
                if (!file.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
                {
                    try
                    {
                        await _fileUtil.Delete(file, ignoreMissing: true, log: false, cancellationToken);
                        _fileDeleted(_logger, file, null);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError(ex, "Failed to delete file: {FilePath}", file);
                    }
                }
            }

            // Delete all empty subdirectories
            List<string> dirs = await _directoryUtil.GetAllDirectoriesRecursively(directoryPath, cancellationToken);
            // Process children before parents without allocating LINQ sorting buffers.
            dirs.Sort(static (left, right) => right.Length.CompareTo(left.Length));
            foreach (string dir in dirs)
            {
                try
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!System.IO.Directory.EnumerateFileSystemEntries(dir).Any())
                    {
                        await _directoryUtil.Delete(dir, cancellationToken);
                        _directoryDeleted(_logger, dir, null);
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Failed to delete directory: {DirectoryPath}", dir);
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "An error occurred while cleaning the directory: {DirectoryPath}", directoryPath);
        }
    }

    private async ValueTask BuildAndPush(string gitDirectory, CancellationToken cancellationToken)
    {
        string projFilePath = Path.Combine(gitDirectory, "src", Constants.Library, $"{Constants.Library}.csproj");

        await _dotnetUtil.Restore(projFilePath, cancellationToken: cancellationToken);

        bool successful = await _dotnetUtil.Build(projFilePath, true, "Release", false, cancellationToken: cancellationToken);

        if (!successful)
        {
            _logger.LogError("Build was not successful, exiting...");
            return;
        }

        string gitHubToken = EnvironmentUtil.GetVariableStrict("GH__TOKEN");

        string name = EnvironmentUtil.GetVariableStrict("GIT__NAME");
        string email = EnvironmentUtil.GetVariableStrict("GIT__EMAIL");

        await _gitUtil.CommitAndPush(gitDirectory, $"Update {Constants.Library}", gitHubToken, name, email, cancellationToken);
    }
}
