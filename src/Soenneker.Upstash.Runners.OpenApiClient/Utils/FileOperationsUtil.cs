using Soenneker.Utils.Directory.Abstract;
using Soenneker.Utils.File.Abstract;
using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Soenneker.Git.Util.Abstract;
using Soenneker.Kiota.Util.Abstract;
using Soenneker.OpenApi.Fixer.Abstract;
using Soenneker.Upstash.Runners.OpenApiClient.Utils.Abstract;
using Soenneker.Utils.Dotnet.Abstract;
using Soenneker.Utils.Environment;
using Soenneker.Utils.File.Download.Abstract;
using Soenneker.Utils.Yaml.Abstract;

namespace Soenneker.Upstash.Runners.OpenApiClient.Utils;

public sealed class FileOperationsUtil(
    ILogger<FileOperationsUtil> logger,
    IConfiguration configuration,
    IServiceProvider services,
    IDotnetUtil dotnetUtil,
    IFileDownloadUtil fileDownloadUtil,
    IKiotaUtil kiotaUtil,
    IOpenApiFixer openApiFixer,
    IYamlUtil yamlUtil, IFileUtil fileUtil, IDirectoryUtil directoryUtil) : IFileOperationsUtil
{
    public async ValueTask Process(CancellationToken cancellationToken = default)
    {
        string? localDirectory = configuration["Upstash:TargetDirectory"];
        bool push = configuration.GetValue("Upstash:Push", false);
        if (push && !string.IsNullOrWhiteSpace(localDirectory))
            throw new InvalidOperationException("Upstash:Push cannot be used with Upstash:TargetDirectory. Publishing uses a fresh clone.");

        string gitDirectory = string.IsNullOrWhiteSpace(localDirectory)
            ? await services.GetRequiredService<IGitUtil>().CloneToTempDirectory($"https://github.com/soenneker/{Constants.Library.ToLowerInvariant()}", cancellationToken: cancellationToken)
            : Path.GetFullPath(localDirectory);
        string srcDirectory = Path.Combine(gitDirectory, "src", Constants.Library);
        string projectPath = Path.Combine(srcDirectory, $"{Constants.Library}.csproj");
        if (!await fileUtil.Exists(projectPath, cancellationToken))
            throw new InvalidOperationException($"Target must contain {projectPath}.");

        // Generate and compile separately so a failed download, generation, or build preserves the existing client.
        string stagingDirectory = Path.Combine(Path.GetTempPath(), "soenneker-upstash", Guid.NewGuid().ToString("N"));
        await fileUtil.CreateDirectory(stagingDirectory, cancellationToken: cancellationToken);
        try
        {
            string documentUrl = configuration["Upstash:ClientGenerationUrl"] ??
                "https://raw.githubusercontent.com/upstash/docs/main/devops/developer-api/openapi.yaml";
            string? documentPath = await fileDownloadUtil.Download(documentUrl, Path.Combine(stagingDirectory, "openapi.json"),
                fileExtension: ".json", cancellationToken: cancellationToken);
            if (documentPath is null)
                throw new InvalidOperationException("Upstash OpenAPI document download failed.");

            if (!await StartsWithJsonObject(documentPath, cancellationToken))
            {
                string convertedPath = Path.Combine(stagingDirectory, "openapi.converted.json");
                await yamlUtil.SaveAsJson(documentPath, convertedPath, cancellationToken: cancellationToken);
                documentPath = convertedPath;
            }

            string fixedPath = Path.Combine(stagingDirectory, "openapi.fixed.json");
            await openApiFixer.Fix(documentPath, fixedPath, cancellationToken);
            await kiotaUtil.EnsureInstalled(cancellationToken);
            await kiotaUtil.Generate(fixedPath, "UpstashOpenApiClient", Constants.Library, stagingDirectory, cancellationToken);

            string generatedDirectory = Path.Combine(stagingDirectory, "src", Constants.Library);
            if (!await fileUtil.Exists(Path.Combine(generatedDirectory, "UpstashOpenApiClient.cs"), cancellationToken))
                throw new InvalidOperationException("Kiota did not generate UpstashOpenApiClient.cs.");

            string stagedProjectPath = Path.Combine(generatedDirectory, $"{Constants.Library}.csproj");
            // FileUtil.Copy overwrites; staging must fail if this project already exists.
            File.Copy(projectPath, stagedProjectPath);
            if (!await dotnetUtil.Build(stagedProjectPath, true, "Release", restore: true, cancellationToken: cancellationToken))
                throw new InvalidOperationException("Generated Upstash client failed to build; existing source was preserved.");

            // The client project contains generated C# only. Keep project files, build output, and metadata intact.
            EnsureNoLinkedDirectories(srcDirectory);
            foreach (string file in await directoryUtil.GetFilesByExtension(srcDirectory, ".cs", recursive: true, cancellationToken: cancellationToken))
            {
                if (IsBuildOutput(srcDirectory, file))
                    continue;
                await fileUtil.Delete(file, cancellationToken: cancellationToken);
            }

            foreach (string file in await directoryUtil.GetFilesByExtension(generatedDirectory, "", true, cancellationToken))
            {
                if (IsBuildOutput(generatedDirectory, file) || file.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase) ||
                    file.EndsWith(".log", StringComparison.OrdinalIgnoreCase))
                    continue;
                string destination = Path.Combine(srcDirectory, Path.GetRelativePath(generatedDirectory, file));
                await fileUtil.CreateDirectory(Path.GetDirectoryName(destination)!, cancellationToken: cancellationToken);
                await fileUtil.Copy(file, destination, cancellationToken: cancellationToken);
            }
            await fileUtil.Copy(fixedPath, Path.Combine(gitDirectory, "openapi.fixed.json"), cancellationToken: cancellationToken);

            if (push)
            {
                await services.GetRequiredService<IGitUtil>().CommitAndPush(gitDirectory, "Regenerate Upstash Developer API client",
                    EnvironmentUtil.GetVariableStrict("GH__TOKEN"), EnvironmentUtil.GetVariableStrict("GIT__NAME"),
                    EnvironmentUtil.GetVariableStrict("GIT__EMAIL"), cancellationToken);
            }
            logger.LogInformation("Generated and built Upstash client at {Directory}. Pushed: {Push}", gitDirectory, push);
        }
        finally
        {
            await directoryUtil.Delete(stagingDirectory);
        }
    }

    private static bool IsBuildOutput(string root, string file)
    {
        string relative = Path.GetRelativePath(root, file);
        return relative.StartsWith("bin" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
               relative.StartsWith("obj" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    private static void EnsureNoLinkedDirectories(string directory)
    {
        if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidOperationException("The generated source directory cannot contain directory links.");
        foreach (string child in Directory.EnumerateDirectories(directory))
            EnsureNoLinkedDirectories(child);
    }

    private async ValueTask<bool> StartsWithJsonObject(string path, CancellationToken cancellationToken)
    {
        using var reader = new StreamReader(fileUtil.OpenRead(path), bufferSize: 128);
        char[] buffer = System.Buffers.ArrayPool<char>.Shared.Rent(128);
        try
        {
            int count;
            while ((count = await reader.ReadAsync(buffer.AsMemory(0, 128), cancellationToken)) != 0)
            {
                ReadOnlySpan<char> text = buffer.AsSpan(0, count).TrimStart();
                if (!text.IsEmpty)
                    return text[0] == '{';
            }

            return false;
        }
        finally
        {
            System.Buffers.ArrayPool<char>.Shared.Return(buffer, clearArray: true);
        }
    }
}
