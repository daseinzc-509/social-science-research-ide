using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using SRA.Desktop.Models;

namespace SRA.Desktop.Services;

public sealed class SraApiClient : IDisposable
{
    private readonly HttpClient _http;
    private readonly List<string> _temporaryPdfs = [];
    private readonly JsonSerializerOptions _jsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public SraApiClient(string baseUrl, string? desktopSessionToken = null)
    {
        if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
        {
            throw new ArgumentException("SRA API base URL must be an absolute HTTP(S) URL.", nameof(baseUrl));
        }
        BaseUri = new Uri(uri.ToString().TrimEnd('/') + "/", UriKind.Absolute);
        _http = new HttpClient
        {
            BaseAddress = BaseUri,
            Timeout = TimeSpan.FromMinutes(6),
        };
        if (!string.IsNullOrEmpty(desktopSessionToken))
            _http.DefaultRequestHeaders.Add("X-SRA-Desktop-Token", desktopSessionToken);
    }

    public Uri BaseUri { get; }
    public Uri DocsUri => new(BaseUri, "docs");
    public Uri PaperPdfUri(string paperId) => new(BaseUri, $"api/v1/papers/{Uri.EscapeDataString(paperId)}/pdf");

    /// <summary>
    /// The bundled backend requires a secret header for PDF access. An external
    /// PDF viewer cannot add that header, so save a short-lived user-only temp
    /// copy and open the local file instead of leaking a bearer token in a URL.
    /// </summary>
    public async Task<string> DownloadPdfForOpenAsync(string paperId, CancellationToken cancellationToken = default)
    {
        var folder = Path.Combine(DesktopStoragePaths.Cache, "pdf-viewer", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        if (!OperatingSystem.IsWindows())
            new DirectoryInfo(folder).UnixFileMode =
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
        var destination = Path.Combine(folder, "paper.pdf");
        try
        {
            using var response = await _http.GetAsync(
                $"api/v1/papers/{Uri.EscapeDataString(paperId)}/pdf",
                HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            await EnsureSuccessAsync(response, cancellationToken);
            await using (var output = File.Create(destination))
            {
                await response.Content.CopyToAsync(output, cancellationToken);
            }
            _temporaryPdfs.Add(folder);
            return destination;
        }
        catch
        {
            try { Directory.Delete(folder, recursive: true); } catch (IOException) { }
            throw;
        }
    }

    public Task<JsonElement> GetStorageInventoryAsync(CancellationToken cancellationToken = default) =>
        GetJsonAsync<JsonElement>("api/v1/settings/storage", cancellationToken);

    public Task<HealthResponse> GetHealthAsync(CancellationToken cancellationToken = default) =>
        GetJsonAsync<HealthResponse>("api/v1/health", cancellationToken);

    public async Task<IReadOnlyList<PaperSummary>> GetPapersAsync(
        CancellationToken cancellationToken = default,
        string? query = null,
        string? projectId = null)
    {
        var queryParts = new List<string>();
        if (!string.IsNullOrWhiteSpace(query))
            queryParts.Add("q=" + Uri.EscapeDataString(query.Trim()));
        if (!string.IsNullOrWhiteSpace(projectId))
            queryParts.Add("project_id=" + Uri.EscapeDataString(projectId.Trim()));
        var url = queryParts.Count == 0 ? "api/v1/papers" : "api/v1/papers?" + string.Join("&", queryParts);
        var response = await GetJsonAsync<PaperListResponse>(url, cancellationToken);
        return response.Papers;
    }

    public Task<SearchResponse> SearchLibraryAsync(
        string query,
        string? projectId = null,
        IEnumerable<string>? sourceKinds = null,
        int limit = 50,
        CancellationToken cancellationToken = default)
    {
        var url = $"api/v1/papers/search?q={Uri.EscapeDataString(query ?? "")}&limit={Math.Clamp(limit, 1, 200)}";
        if (!string.IsNullOrWhiteSpace(projectId))
            url += $"&project_id={Uri.EscapeDataString(projectId.Trim())}";
        if (sourceKinds is not null)
        {
            foreach (var kind in sourceKinds)
            {
                if (!string.IsNullOrWhiteSpace(kind))
                    url += $"&source_kind={Uri.EscapeDataString(kind.Trim())}";
            }
        }
        return GetJsonAsync<SearchResponse>(url, cancellationToken);
    }

    public async Task<IReadOnlyList<ProjectSummaryView>> GetProjectsAsync(CancellationToken cancellationToken = default)
    {
        var response = await GetJsonAsync<ProjectListResponse>("api/v1/projects", cancellationToken);
        return response.Projects;
    }

    public async Task<ProjectSummaryView> CreateProjectAsync(
        string name,
        string description = "",
        string researchQuestion = "",
        CancellationToken cancellationToken = default)
    {
        using var response = await _http.PostAsJsonAsync(
            "api/v1/projects",
            new { name, description, research_question = researchQuestion },
            _jsonOptions,
            cancellationToken);
        return await ReadJsonAsync<ProjectSummaryView>(response, cancellationToken);
    }

    public Task<JsonElement> GetProjectDetailAsync(
        string projectId,
        CancellationToken cancellationToken = default) =>
        GetJsonAsync<JsonElement>(
            $"api/v1/projects/{Uri.EscapeDataString(projectId)}",
            cancellationToken);

    public async Task<ProjectSummaryView> UpdateProjectAsync(
        string projectId,
        string? name = null,
        string? description = null,
        string? researchQuestion = null,
        CancellationToken cancellationToken = default)
    {
        using var response = await _http.PutAsJsonAsync(
            $"api/v1/projects/{Uri.EscapeDataString(projectId)}",
            new { name, description, research_question = researchQuestion },
            _jsonOptions,
            cancellationToken);
        return await ReadJsonAsync<ProjectSummaryView>(response, cancellationToken);
    }

    public async Task<JsonElement> DeleteProjectAsync(
        string projectId,
        CancellationToken cancellationToken = default)
    {
        using var response = await _http.DeleteAsync(
            $"api/v1/projects/{Uri.EscapeDataString(projectId)}",
            cancellationToken);
        return await ReadJsonAsync<JsonElement>(response, cancellationToken);
    }

    public async Task<JsonElement> UpsertProjectPaperAsync(
        string projectId,
        string paperId,
        string readingStatus = "queued",
        string projectNote = "",
        CancellationToken cancellationToken = default)
    {
        using var response = await _http.PostAsJsonAsync(
            $"api/v1/projects/{Uri.EscapeDataString(projectId)}/papers/{Uri.EscapeDataString(paperId)}",
            new { reading_status = readingStatus, project_note = projectNote },
            _jsonOptions,
            cancellationToken);
        return await ReadJsonAsync<JsonElement>(response, cancellationToken);
    }

    public async Task<JsonElement> RemoveProjectPaperAsync(
        string projectId,
        string paperId,
        CancellationToken cancellationToken = default)
    {
        using var response = await _http.DeleteAsync(
            $"api/v1/projects/{Uri.EscapeDataString(projectId)}/papers/{Uri.EscapeDataString(paperId)}",
            cancellationToken);
        return await ReadJsonAsync<JsonElement>(response, cancellationToken);
    }

    public Task<JsonElement> GetProjectEvidenceMatrixAsync(
        string projectId,
        CancellationToken cancellationToken = default) =>
        GetJsonAsync<JsonElement>(
            $"api/v1/projects/{Uri.EscapeDataString(projectId)}/evidence-matrix",
            cancellationToken);

    public Task<string> GetProjectEvidenceMatrixCsvAsync(
        string projectId,
        CancellationToken cancellationToken = default) =>
        GetTextAsync(
            $"api/v1/projects/{Uri.EscapeDataString(projectId)}/evidence-matrix.csv",
            cancellationToken);

    public Task<string> GetProjectEvidenceMatrixMarkdownAsync(
        string projectId,
        CancellationToken cancellationToken = default) =>
        GetTextAsync(
            $"api/v1/projects/{Uri.EscapeDataString(projectId)}/evidence-matrix.md",
            cancellationToken);

    public Task<JsonElement> GetProjectNotesAsync(
        string projectId,
        CancellationToken cancellationToken = default) =>
        GetJsonAsync<JsonElement>(
            $"api/v1/projects/{Uri.EscapeDataString(projectId)}/notes",
            cancellationToken);

    public async Task<JsonElement> CreateProjectNoteAsync(
        string projectId,
        string note,
        string title = "",
        CancellationToken cancellationToken = default)
    {
        using var response = await _http.PostAsJsonAsync(
            $"api/v1/projects/{Uri.EscapeDataString(projectId)}/notes",
            new { title = title ?? "", note },
            _jsonOptions,
            cancellationToken);
        return await ReadJsonAsync<JsonElement>(response, cancellationToken);
    }

    public async Task<JsonElement> UpdateProjectNoteAsync(
        string projectId,
        string noteId,
        string title,
        string note,
        CancellationToken cancellationToken = default)
    {
        using var response = await _http.PutAsJsonAsync(
            $"api/v1/projects/{Uri.EscapeDataString(projectId)}/notes/{Uri.EscapeDataString(noteId)}",
            new { title = title ?? "", note },
            _jsonOptions,
            cancellationToken);
        return await ReadJsonAsync<JsonElement>(response, cancellationToken);
    }

    public async Task<JsonElement> DeleteProjectNoteAsync(
        string projectId,
        string noteId,
        CancellationToken cancellationToken = default)
    {
        using var response = await _http.DeleteAsync(
            $"api/v1/projects/{Uri.EscapeDataString(projectId)}/notes/{Uri.EscapeDataString(noteId)}",
            cancellationToken);
        return await ReadJsonAsync<JsonElement>(response, cancellationToken);
    }

    public async Task<JsonElement> PreviewProjectSynthesisAsync(
        string projectId,
        bool includeUnreviewed = true,
        bool includeProjectNotes = false,
        bool includePaperNotes = false,
        bool includeReviewNotes = false,
        string focusInstruction = "",
        CancellationToken cancellationToken = default)
    {
        using var response = await _http.PostAsJsonAsync(
            $"api/v1/projects/{Uri.EscapeDataString(projectId)}/synthesis/preview",
            new
            {
                include_unreviewed = includeUnreviewed,
                include_project_notes = includeProjectNotes,
                include_paper_notes = includePaperNotes,
                include_review_notes = includeReviewNotes,
                focus_instruction = focusInstruction ?? "",
            },
            _jsonOptions,
            cancellationToken);
        return await ReadJsonAsync<JsonElement>(response, cancellationToken);
    }

    public async Task<JsonElement> RunProjectSynthesisAsync(
        string projectId,
        string expectedSnapshotDigest,
        bool approveExternalSend,
        bool acknowledgeApiCost,
        bool includeUnreviewed = true,
        bool includeProjectNotes = false,
        bool includePaperNotes = false,
        bool includeReviewNotes = false,
        string focusInstruction = "",
        CancellationToken cancellationToken = default)
    {
        using var response = await _http.PostAsJsonAsync(
            $"api/v1/projects/{Uri.EscapeDataString(projectId)}/synthesis/run",
            new
            {
                expected_snapshot_digest = expectedSnapshotDigest,
                approve_external_send = approveExternalSend,
                acknowledge_api_cost = acknowledgeApiCost,
                include_unreviewed = includeUnreviewed,
                include_project_notes = includeProjectNotes,
                include_paper_notes = includePaperNotes,
                include_review_notes = includeReviewNotes,
                focus_instruction = focusInstruction ?? "",
            },
            _jsonOptions,
            cancellationToken);
        return await ReadJsonAsync<JsonElement>(response, cancellationToken);
    }

    public Task<JsonElement> ListProjectSynthesesAsync(
        string projectId,
        CancellationToken cancellationToken = default) =>
        GetJsonAsync<JsonElement>(
            $"api/v1/projects/{Uri.EscapeDataString(projectId)}/syntheses",
            cancellationToken);

    public Task<JsonElement> GetProjectSynthesisAsync(
        string projectId,
        string synthesisId,
        CancellationToken cancellationToken = default) =>
        GetJsonAsync<JsonElement>(
            $"api/v1/projects/{Uri.EscapeDataString(projectId)}/syntheses/{Uri.EscapeDataString(synthesisId)}",
            cancellationToken);

    public Task<string> GetProjectSynthesisMarkdownAsync(
        string projectId,
        string synthesisId,
        CancellationToken cancellationToken = default) =>
        GetTextAsync(
            $"api/v1/projects/{Uri.EscapeDataString(projectId)}/syntheses/{Uri.EscapeDataString(synthesisId)}/report.md",
            cancellationToken);

    public async Task<JsonElement> DeleteProjectSynthesisAsync(
        string projectId,
        string synthesisId,
        CancellationToken cancellationToken = default)
    {
        using var response = await _http.DeleteAsync(
            $"api/v1/projects/{Uri.EscapeDataString(projectId)}/syntheses/{Uri.EscapeDataString(synthesisId)}",
            cancellationToken);
        return await ReadJsonAsync<JsonElement>(response, cancellationToken);
    }

    public Task<PaperDetailResponse> GetPaperAsync(string paperId, CancellationToken cancellationToken = default) =>
        GetJsonAsync<PaperDetailResponse>($"api/v1/papers/{Uri.EscapeDataString(paperId)}", cancellationToken);

    public Task<JsonElement> GetDashboardAsync(CancellationToken cancellationToken = default) =>
        GetJsonAsync<JsonElement>("api/v1/dashboard", cancellationToken);

    public Task<JsonElement> GetDoctorAsync(bool deep = false, CancellationToken cancellationToken = default) =>
        GetJsonAsync<JsonElement>($"api/v1/maintenance/doctor?deep={(deep ? "true" : "false")}", cancellationToken);

    public async Task<JsonElement> PruneCacheAsync(bool apply, bool vacuum, CancellationToken cancellationToken = default)
    {
        using var response = await _http.PostAsJsonAsync(
            "api/v1/maintenance/prune-cache",
            new { all_runs = false, apply, vacuum },
            _jsonOptions,
            cancellationToken
        );
        return await ReadJsonAsync<JsonElement>(response, cancellationToken);
    }

    /// <summary>流式导出研究库 SQLite 在线备份 .zip，绝不把大体积归档加载进内存，亦不含 API Key。</summary>
    public async Task<long> DownloadBackupArchiveToStreamAsync(
        bool includePdfs,
        Stream destination,
        CancellationToken cancellationToken = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "api/v1/maintenance/backup")
        {
            Content = JsonContent.Create(new { include_pdfs = includePdfs }, options: _jsonOptions),
        };
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
        await using var source = await response.Content.ReadAsStreamAsync(cancellationToken);
        var buffer = new byte[128 * 1024];
        long total = 0;
        int read;
        while ((read = await source.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken)) > 0)
        {
            await destination.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
            total += read;
        }
        await destination.FlushAsync(cancellationToken);
        return total;
    }

    /// <summary>上传 .zip 研究库备份包执行只读完整性与 SHA-256 校验。</summary>
    public async Task<JsonElement> VerifyBackupArchiveAsync(
        Stream zipStream,
        string fileName,
        CancellationToken cancellationToken = default)
    {
        using var form = new MultipartFormDataContent();
        using var content = new StreamContent(zipStream);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/zip");
        var cleanName = string.IsNullOrWhiteSpace(fileName) ? "backup.zip" : Path.GetFileName(fileName);
        form.Add(content, "file", cleanName);
        using var response = await _http.PostAsync("api/v1/maintenance/backup/verify", form, cancellationToken);
        return await ReadJsonAsync<JsonElement>(response, cancellationToken);
    }

    public async Task<string> GetReadingReportAsync(string paperId, CancellationToken cancellationToken = default) =>
        await GetTextAsync($"api/v1/papers/{Uri.EscapeDataString(paperId)}/reading-report", cancellationToken);

    public async Task<string> GetCardJsonAsync(string paperId, CancellationToken cancellationToken = default) =>
        await GetTextAsync($"api/v1/papers/{Uri.EscapeDataString(paperId)}/card.json", cancellationToken);

    public async Task<string> GetParsedTextAsync(string paperId, CancellationToken cancellationToken = default) =>
        await GetTextAsync($"api/v1/papers/{Uri.EscapeDataString(paperId)}/text.txt", cancellationToken);

    public async Task<string> GetReferencesJsonAsync(string paperId, CancellationToken cancellationToken = default) =>
        await GetTextAsync($"api/v1/papers/{Uri.EscapeDataString(paperId)}/references.json", cancellationToken);

    public async Task<string> GetReferencesBibtexAsync(string paperId, CancellationToken cancellationToken = default) =>
        await GetTextAsync($"api/v1/papers/{Uri.EscapeDataString(paperId)}/references.bib", cancellationToken);

    public async Task<string> GetPaperRisAsync(string paperId, CancellationToken cancellationToken = default) =>
        await GetTextAsync($"api/v1/papers/{Uri.EscapeDataString(paperId)}/citation.ris", cancellationToken);

    public async Task<string> GetProjectRisAsync(string projectId, CancellationToken cancellationToken = default) =>
        await GetTextAsync($"api/v1/projects/{Uri.EscapeDataString(projectId)}/citations.ris", cancellationToken);

    public async Task<JobAccepted> StartAnalysisAsync(string paperId, AnalysisRequest request, CancellationToken cancellationToken = default)
    {
        using var response = await _http.PostAsJsonAsync(
            $"api/v1/papers/{Uri.EscapeDataString(paperId)}/analyze",
            request,
            _jsonOptions,
            cancellationToken
        );
        return await ReadJsonAsync<JobAccepted>(response, cancellationToken);
    }

    public async Task<JobAccepted> StartBatchAnalysisAsync(
        IEnumerable<string>? paperIds = null,
        string? projectId = null,
        CancellationToken cancellationToken = default)
    {
        using var response = await _http.PostAsJsonAsync(
            "api/v1/batch-analyze",
            new
            {
                paper_ids = paperIds?.ToArray(),
                project_id = string.IsNullOrWhiteSpace(projectId) ? null : projectId.Trim(),
            },
            _jsonOptions,
            cancellationToken
        );
        return await ReadJsonAsync<JobAccepted>(response, cancellationToken);
    }

    public async Task<JobAccepted> StartReparseAsync(string paperId, CancellationToken cancellationToken = default)
    {
        using var response = await _http.PostAsync(
            $"api/v1/papers/{Uri.EscapeDataString(paperId)}/reparse",
            content: null,
            cancellationToken
        );
        return await ReadJsonAsync<JobAccepted>(response, cancellationToken);
    }

    public async Task<JsonElement> ExtractReferencesAsync(string paperId, CancellationToken cancellationToken = default)
    {
        using var response = await _http.PostAsync(
            $"api/v1/papers/{Uri.EscapeDataString(paperId)}/references/extract",
            content: null,
            cancellationToken
        );
        return await ReadJsonAsync<JsonElement>(response, cancellationToken);
    }

    public async Task<JsonElement> ExtractReferencesBatchAsync(IEnumerable<string>? paperIds = null, CancellationToken cancellationToken = default)
    {
        using var response = await _http.PostAsJsonAsync(
            "api/v1/references/extract-batch",
            new { paper_ids = paperIds?.ToArray() },
            _jsonOptions,
            cancellationToken
        );
        return await ReadJsonAsync<JsonElement>(response, cancellationToken);
    }

    public async Task<JsonElement> SaveMetadataAsync(string paperId, MetadataOverrideUpdate update, CancellationToken cancellationToken = default)
    {
        using var response = await _http.PostAsJsonAsync(
            $"api/v1/papers/{Uri.EscapeDataString(paperId)}/metadata",
            update,
            _jsonOptions,
            cancellationToken
        );
        return await ReadJsonAsync<JsonElement>(response, cancellationToken);
    }

    public async Task ResetMetadataAsync(string paperId, CancellationToken cancellationToken = default)
    {
        using var response = await _http.DeleteAsync($"api/v1/papers/{Uri.EscapeDataString(paperId)}/metadata", cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
    }

    public async Task<JsonElement> CreatePaperNoteAsync(
        string paperId,
        string note,
        string title = "",
        int? pageNumber = null,
        CancellationToken cancellationToken = default)
    {
        using var response = await _http.PostAsJsonAsync(
            $"api/v1/papers/{Uri.EscapeDataString(paperId)}/notes",
            new { title, note, page_number = pageNumber },
            _jsonOptions,
            cancellationToken);
        return await ReadJsonAsync<JsonElement>(response, cancellationToken);
    }

    public async Task<JsonElement> UpdatePaperNoteAsync(
        string paperId,
        string noteId,
        string title,
        string note,
        int? pageNumber,
        CancellationToken cancellationToken = default)
    {
        using var response = await _http.PutAsJsonAsync(
            $"api/v1/papers/{Uri.EscapeDataString(paperId)}/notes/{Uri.EscapeDataString(noteId)}",
            new { title, note, page_number = pageNumber },
            _jsonOptions,
            cancellationToken);
        return await ReadJsonAsync<JsonElement>(response, cancellationToken);
    }

    public async Task<JsonElement> DeletePaperNoteAsync(
        string paperId,
        string noteId,
        CancellationToken cancellationToken = default)
    {
        using var response = await _http.DeleteAsync(
            $"api/v1/papers/{Uri.EscapeDataString(paperId)}/notes/{Uri.EscapeDataString(noteId)}",
            cancellationToken);
        return await ReadJsonAsync<JsonElement>(response, cancellationToken);
    }

    public async Task<JsonElement> UpsertClaimReviewAsync(
        string paperId,
        string claimId,
        string userStatus,
        string fieldName = "",
        string originalStatement = "",
        string correctedStatement = "",
        string note = "",
        CancellationToken cancellationToken = default)
    {
        using var response = await _http.PutAsJsonAsync(
            $"api/v1/papers/{Uri.EscapeDataString(paperId)}/claim-reviews/{Uri.EscapeDataString(claimId)}",
            new
            {
                user_status = userStatus,
                field_name = fieldName,
                original_statement = originalStatement,
                corrected_statement = correctedStatement,
                note,
            },
            _jsonOptions,
            cancellationToken);
        return await ReadJsonAsync<JsonElement>(response, cancellationToken);
    }

    public async Task<JsonElement> DeleteClaimReviewAsync(
        string paperId,
        string claimId,
        CancellationToken cancellationToken = default)
    {
        using var response = await _http.DeleteAsync(
            $"api/v1/papers/{Uri.EscapeDataString(paperId)}/claim-reviews/{Uri.EscapeDataString(claimId)}",
            cancellationToken);
        return await ReadJsonAsync<JsonElement>(response, cancellationToken);
    }

    public async Task<DeletePaperResult> DeletePaperAsync(string paperId, bool deleteFile = true, CancellationToken cancellationToken = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Delete, $"api/v1/papers/{Uri.EscapeDataString(paperId)}")
        {
            Content = JsonContent.Create(new { delete_file = deleteFile }, options: _jsonOptions),
        };
        using var response = await _http.SendAsync(request, cancellationToken);
        return await ReadJsonAsync<DeletePaperResult>(response, cancellationToken);
    }

    public async Task<JobAccepted> ImportPaperAsync(
        Stream pdfStream,
        string fileName,
        string? projectId = null,
        CancellationToken cancellationToken = default)
    {
        using var form = new MultipartFormDataContent();
        using var file = new StreamContent(pdfStream);
        file.Headers.ContentType = new MediaTypeHeaderValue("application/pdf");
        AddPdfFilePart(form, file, "file", fileName);
        if (!string.IsNullOrWhiteSpace(projectId))
        {
            form.Add(new StringContent(projectId.Trim()), "project_id");
        }
        using var response = await _http.PostAsync("api/v1/papers/import", form, cancellationToken);
        return await ReadJsonAsync<JobAccepted>(response, cancellationToken);
    }

    public async Task<JobAccepted> ImportPapersBatchAsync(
        IReadOnlyList<(Stream Stream, string FileName)> files,
        string? projectId = null,
        CancellationToken cancellationToken = default)
    {
        using var form = new MultipartFormDataContent();
        var contents = new List<StreamContent>();
        try
        {
            foreach (var (stream, fileName) in files)
            {
                var content = new StreamContent(stream);
                contents.Add(content);
                content.Headers.ContentType = new MediaTypeHeaderValue("application/pdf");
                AddPdfFilePart(form, content, "files", fileName);
            }
            if (!string.IsNullOrWhiteSpace(projectId))
            {
                form.Add(new StringContent(projectId.Trim()), "project_id");
            }
            using var response = await _http.PostAsync("api/v1/papers/import-batch", form, cancellationToken);
            return await ReadJsonAsync<JobAccepted>(response, cancellationToken);
        }
        finally
        {
            foreach (var content in contents)
            {
                content.Dispose();
            }
        }
    }

    /// <summary>
    /// Preserve Unicode filenames with RFC 5987 filename* (UTF-8 percent encoding).
    /// The ASCII filename fallback ensures parsers that do not support filename*
    /// still receive a valid .pdf name instead of an RFC 2047 encoded word.
    /// </summary>
    private static void AddPdfFilePart(
        MultipartFormDataContent form, StreamContent content, string fieldName, string? fileName)
    {
        var originalName = string.IsNullOrWhiteSpace(fileName)
            ? "upload.pdf"
            : Path.GetFileName(fileName);
        if (string.IsNullOrWhiteSpace(originalName))
            originalName = "upload.pdf";
        form.Add(content, fieldName);
        content.Headers.ContentDisposition = new ContentDispositionHeaderValue("form-data")
        {
            Name = fieldName,
            FileName = "upload.pdf",
            FileNameStar = originalName,
        };
    }

    public Task<JobSnapshot> GetJobAsync(string jobId, CancellationToken cancellationToken = default) =>
        GetJsonAsync<JobSnapshot>($"api/v1/jobs/{Uri.EscapeDataString(jobId)}", cancellationToken);

    public async Task<IReadOnlyList<JobSnapshot>> ListJobsAsync(int limit = 50, CancellationToken cancellationToken = default)
    {
        var response = await GetJsonAsync<JobListResponse>($"api/v1/jobs?limit={Math.Clamp(limit, 1, 200)}", cancellationToken);
        return response.Jobs;
    }

    public async Task<JobSnapshot> CancelJobAsync(string jobId, CancellationToken cancellationToken = default)
    {
        using var response = await _http.PostAsync(
            $"api/v1/jobs/{Uri.EscapeDataString(jobId)}/cancel",
            content: null,
            cancellationToken
        );
        return await ReadJsonAsync<JobSnapshot>(response, cancellationToken);
    }

    private static string BuildJobProgressFingerprint(JobSnapshot snapshot)
    {
        var lastMessage = snapshot.Messages.Count > 0 ? snapshot.Messages[^1] : "";
        if (snapshot.Items.Count == 0)
        {
            return $"{snapshot.Status}|{snapshot.Messages.Count}|{lastMessage}";
        }
        var itemsBuilder = new StringBuilder(snapshot.Items.Count * 16);
        foreach (var item in snapshot.Items)
        {
            itemsBuilder.Append(item.Index)
                .Append(':')
                .Append(item.Status)
                .Append(':')
                .Append(item.Detail)
                .Append(';');
        }
        return $"{snapshot.Status}|{snapshot.Messages.Count}|{lastMessage}|{itemsBuilder}";
    }

    public async Task<JobSnapshot?> TryStreamJobEventsAsync(
        string jobId,
        Action<JobSnapshot>? onProgress = null,
        CancellationToken cancellationToken = default,
        TimeSpan? idleTimeout = null,
        TimeSpan? maxDuration = null)
    {
        var effectiveIdleTimeout = idleTimeout ?? TimeSpan.FromMinutes(30);
        var effectiveMaxDuration = maxDuration ?? TimeSpan.FromHours(6);
        var readLineGrace = TimeSpan.FromMinutes(3);

        var started = DateTimeOffset.UtcNow;
        var lastActivity = started;
        string? lastFingerprint = null;

        using var request = new HttpRequestMessage(
            HttpMethod.Get,
            $"api/v1/jobs/{Uri.EscapeDataString(jobId)}/events");
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));

        using var response = await _http.SendAsync(
            request,
            HttpCompletionOption.ResponseHeadersRead,
            cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        var dataBuffer = new StringBuilder();

        JobSnapshot? DispatchFrame()
        {
            if (dataBuffer.Length == 0)
            {
                return null;
            }
            var json = dataBuffer.ToString();
            dataBuffer.Clear();
            var snapshot = JsonSerializer.Deserialize<JobSnapshot>(json, _jsonOptions)
                ?? throw new SraApiException("SRA SSE stream returned an invalid job payload.");
            var fingerprint = BuildJobProgressFingerprint(snapshot);
            if (!string.Equals(fingerprint, lastFingerprint, StringComparison.Ordinal))
            {
                lastFingerprint = fingerprint;
                lastActivity = DateTimeOffset.UtcNow;
            }
            onProgress?.Invoke(snapshot);
            if (snapshot.Status == "done")
            {
                return snapshot;
            }
            if (snapshot.Status == "cancelled")
            {
                throw new SraJobCancelledException("后台任务已取消。");
            }
            if (snapshot.Status == "error")
            {
                throw new SraApiException(snapshot.Error ?? "SRA background job failed.");
            }
            return null;
        }

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var now = DateTimeOffset.UtcNow;
            if (now - lastActivity > effectiveIdleTimeout)
            {
                throw new TimeoutException(
                    $"后台任务已连续 {(int)effectiveIdleTimeout.TotalMinutes} 分钟没有新进展。"
                    + "后端任务可能仍在运行，请稍后刷新论文库核实，切勿立即重复导入。");
            }
            if (now - started > effectiveMaxDuration)
            {
                throw new TimeoutException(
                    $"后台任务总耗时超过 {(int)effectiveMaxDuration.TotalHours} 小时等待上限。"
                    + "已完成的文档已安全保存，请刷新论文库查看进度。");
            }

            using var lineTimeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            lineTimeoutCts.CancelAfter(readLineGrace);
            string? line;
            try
            {
                line = await reader.ReadLineAsync(lineTimeoutCts.Token);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && lineTimeoutCts.IsCancellationRequested)
            {
                // SSE 通道超过 3 分钟连 keep-alive 都没有，视为半开断流并交给外层平滑降级至幂等轮询
                throw new IOException("SRA SSE stream read timed out; falling back to idempotent polling.");
            }

            if (line is null)
            {
                return DispatchFrame();
            }
            if (line.Length == 0)
            {
                var terminal = DispatchFrame();
                if (terminal is not null)
                {
                    return terminal;
                }
                continue;
            }
            if (line.StartsWith(':'))
            {
                continue;
            }
            if (line.StartsWith("data:", StringComparison.Ordinal))
            {
                var payloadPart = line[5..].TrimStart();
                if (dataBuffer.Length > 0)
                {
                    dataBuffer.Append('\n');
                }
                dataBuffer.Append(payloadPart);
            }
        }
    }

    public async Task<JobSnapshot> WaitForJobAsync(
        string jobId,
        Action<JobSnapshot>? onProgress = null,
        CancellationToken cancellationToken = default,
        TimeSpan? idleTimeout = null,
        TimeSpan? maxDuration = null
    )
    {
        var effectiveIdleTimeout = idleTimeout ?? TimeSpan.FromMinutes(30);
        var effectiveMaxDuration = maxDuration ?? TimeSpan.FromHours(6);
        var started = DateTimeOffset.UtcNow;
        var lastActivity = started;
        string? lastFingerprint = null;

        void TrackProgress(JobSnapshot snapshot)
        {
            var fingerprint = BuildJobProgressFingerprint(snapshot);
            if (!string.Equals(fingerprint, lastFingerprint, StringComparison.Ordinal))
            {
                lastFingerprint = fingerprint;
                lastActivity = DateTimeOffset.UtcNow;
            }
            onProgress?.Invoke(snapshot);
        }

        try
        {
            var streamed = await TryStreamJobEventsAsync(
                jobId,
                TrackProgress,
                cancellationToken,
                effectiveIdleTimeout,
                effectiveMaxDuration);
            if (streamed is not null)
            {
                return streamed;
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException && !cancellationToken.IsCancellationRequested)
        {
            // SSE 连接闪断或不支持时，无缝降级至下方幂等状态轮询，绝不重发上传或付费模型请求
        }
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            JobSnapshot snapshot;
            try
            {
                snapshot = await GetJobAsync(jobId, cancellationToken);
            }
            catch (HttpRequestException) when (!cancellationToken.IsCancellationRequested)
            {
                // Retry only idempotent status GET. A reconnect MUST NOT
                // re-upload PDF or repeat a paid Lite/Pro request.
                await Task.Delay(TimeSpan.FromSeconds(2), cancellationToken);
                try
                {
                    snapshot = await GetJobAsync(jobId, cancellationToken);
                }
                catch (HttpRequestException)
                {
                    await Task.Delay(TimeSpan.FromSeconds(3), cancellationToken);
                    snapshot = await GetJobAsync(jobId, cancellationToken);
                }
            }
            TrackProgress(snapshot);
            if (snapshot.Status == "done")
            {
                return snapshot;
            }
            if (snapshot.Status == "cancelled")
            {
                throw new SraJobCancelledException("后台任务已取消。");
            }
            if (snapshot.Status == "error")
            {
                throw new SraApiException(snapshot.Error ?? "SRA background job failed.");
            }
            var now = DateTimeOffset.UtcNow;
            if (now - lastActivity > effectiveIdleTimeout)
            {
                throw new TimeoutException(
                    $"后台任务已连续 {(int)effectiveIdleTimeout.TotalMinutes} 分钟没有新进展。"
                    + "后端任务可能仍在运行，请稍后刷新论文库核实，切勿立即重复导入。");
            }
            if (now - started > effectiveMaxDuration)
            {
                throw new TimeoutException(
                    $"后台任务总耗时超过 {(int)effectiveMaxDuration.TotalHours} 小时等待上限。"
                    + "已完成的文档已安全保存，请刷新论文库查看进度。");
            }
            await Task.Delay(750, cancellationToken);
        }
    }

    public Task<ModelSettingsView> GetModelSettingsAsync(CancellationToken cancellationToken = default) =>
        GetJsonAsync<ModelSettingsView>("api/v1/settings/models", cancellationToken);

    public async Task<ModelSettingsView> UpdateModelSettingsAsync(ModelSettingsUpdate update, CancellationToken cancellationToken = default)
    {
        using var response = await _http.PutAsJsonAsync("api/v1/settings/models", update, _jsonOptions, cancellationToken);
        return await ReadJsonAsync<ModelSettingsView>(response, cancellationToken);
    }

    // Model Center: real authenticated localhost API, never expose profile API keys.
    public Task<JsonElement> GetModelCenterAsync(CancellationToken cancellationToken = default) =>
        GetJsonAsync<JsonElement>("api/v1/settings/model-center", cancellationToken);

    /// <summary>Save only feature switches, preserving all Vision credentials and model IDs.</summary>
    public async Task<JsonElement> SaveModelCenterEnhancementsAsync(
        bool formulaEnabled, bool visionEnabled, CancellationToken cancellationToken = default)
    {
        using var response = await _http.PutAsJsonAsync(
            "api/v1/settings/model-center/enhancements",
            new { formula_enabled = formulaEnabled, vision_enabled = visionEnabled },
            _jsonOptions, cancellationToken);
        return await ReadJsonAsync<JsonElement>(response, cancellationToken);
    }

    public async Task<JsonElement> SaveModelCenterNetworkAsync(object data, CancellationToken cancellationToken = default)
    {
        using var response = await _http.PutAsJsonAsync(
            "api/v1/settings/model-center/network", data, _jsonOptions, cancellationToken);
        return await ReadJsonAsync<JsonElement>(response, cancellationToken);
    }

    public async Task<JsonElement> SaveNamedModelProfileAsync(object data, CancellationToken cancellationToken = default)
    {
        using var response = await _http.PostAsJsonAsync(
            "api/v1/settings/model-center/profiles", data, _jsonOptions, cancellationToken);
        return await ReadJsonAsync<JsonElement>(response, cancellationToken);
    }

    public async Task<JsonElement> ImportExistingNamedModelProfilesAsync(CancellationToken cancellationToken = default)
    {
        using var response = await _http.PostAsync(
            "api/v1/settings/model-center/profiles/import-existing", content: null, cancellationToken);
        return await ReadJsonAsync<JsonElement>(response, cancellationToken);
    }

    public async Task<JsonElement> DeleteNamedModelProfileAsync(string id, CancellationToken cancellationToken = default)
    {
        using var response = await _http.DeleteAsync(
            $"api/v1/settings/model-center/profiles/{Uri.EscapeDataString(id)}", cancellationToken);
        return await ReadJsonAsync<JsonElement>(response, cancellationToken);
    }

    public async Task<JsonElement> ActivateNamedModelProfileAsync(string stage, string id, CancellationToken cancellationToken = default)
    {
        using var response = await _http.PostAsJsonAsync(
            "api/v1/settings/model-center/activate",
            new { slot = stage, profile_id = id }, _jsonOptions, cancellationToken);
        return await ReadJsonAsync<JsonElement>(response, cancellationToken);
    }

    public Task<JsonElement> GetNamedModelCatalogAsync(string id, CancellationToken cancellationToken = default) =>
        GetJsonAsync<JsonElement>(
            $"api/v1/settings/model-center/profiles/{Uri.EscapeDataString(id)}/models", cancellationToken);

    /// <summary>免保存临时探测服务商可用模型列表（密钥仅用于本次只读查询，绝不落盘或回显）。</summary>
    public async Task<JsonElement> DiscoverProviderModelsAsync(
        string baseUrl,
        string? apiKey = null,
        string? profileId = null,
        CancellationToken cancellationToken = default)
    {
        using var response = await _http.PostAsJsonAsync(
            "api/v1/settings/model-center/discover-models",
            new
            {
                base_url = baseUrl,
                api_key = string.IsNullOrWhiteSpace(apiKey) ? null : apiKey,
                profile_id = string.IsNullOrWhiteSpace(profileId) ? null : profileId,
            },
            _jsonOptions,
            cancellationToken);
        return await ReadJsonAsync<JsonElement>(response, cancellationToken);
    }

    public async Task<JsonElement> TestNamedModelProfileAsync(string id, CancellationToken cancellationToken = default)
    {
        using var response = await _http.PostAsync(
            $"api/v1/settings/model-center/test/{Uri.EscapeDataString(id)}", content: null, cancellationToken);
        return await ReadJsonAsync<JsonElement>(response, cancellationToken);
    }

    public async Task<JsonElement> SetManagedDoclingModelModeAsync(bool enabled, CancellationToken cancellationToken = default)
    {
        using var response = await _http.PutAsJsonAsync(
            "api/v1/settings/model-center/models/mode", new { enabled }, _jsonOptions, cancellationToken);
        return await ReadJsonAsync<JsonElement>(response, cancellationToken);
    }

    public async Task<JobAccepted> StartDoclingModelOperationAsync(
        bool download, bool formula, CancellationToken cancellationToken = default)
    {
        var route = download ? "download" : "verify";
        using var response = await _http.PostAsJsonAsync(
            $"api/v1/settings/model-center/models/{route}",
            new { formula }, _jsonOptions, cancellationToken);
        return await ReadJsonAsync<JobAccepted>(response, cancellationToken);
    }

    public Task<JsonElement> GetDoclingEngineStatusAsync(CancellationToken cancellationToken = default) =>
        GetJsonAsync<JsonElement>("api/v1/settings/model-center/engine", cancellationToken);

    public async Task<JobAccepted> StartInstallDoclingEngineAsync(
        string mirrorPreset = "default",
        string customPypiIndex = "",
        CancellationToken cancellationToken = default)
    {
        using var response = await _http.PostAsJsonAsync(
            "api/v1/settings/model-center/engine/install",
            new { mirror_preset = mirrorPreset, custom_pypi_index = customPypiIndex },
            _jsonOptions,
            cancellationToken);
        return await ReadJsonAsync<JobAccepted>(response, cancellationToken);
    }

    public async Task<JobAccepted> StartVerifyDoclingEngineAsync(CancellationToken cancellationToken = default)
    {
        using var response = await _http.PostAsync(
            "api/v1/settings/model-center/engine/verify",
            content: null,
            cancellationToken);
        return await ReadJsonAsync<JobAccepted>(response, cancellationToken);
    }

    public async Task<JsonElement> DeleteDoclingEngineAsync(CancellationToken cancellationToken = default)
    {
        using var response = await _http.DeleteAsync(
            "api/v1/settings/model-center/engine",
            cancellationToken);
        return await ReadJsonAsync<JsonElement>(response, cancellationToken);
    }

    // SRA Region Review v3: authenticated local API bridge

    /// <summary>Render a paper PDF page without exposing the desktop token in the URL.</summary>
    public async Task<(byte[] Png, int Pages, double PageWidth, double PageHeight)> GetRegionReviewPageAsync(
        string paperId, int pageNumber, CancellationToken cancellationToken = default)
    {
        using var response = await _http.GetAsync(
            $"api/v1/papers/{Uri.EscapeDataString(paperId)}/region-review/pages/{pageNumber}.png",
            cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
        static string RequiredHeader(HttpResponseMessage reply, string name)
        {
            if (!reply.Headers.TryGetValues(name, out var values))
                throw new InvalidOperationException($"PDF review backend omitted {name}");
            return values.FirstOrDefault() ?? throw new InvalidOperationException(name + " is empty");
        }
        var pageCount = int.Parse(RequiredHeader(response, "X-SRA-Page-Count"),
            System.Globalization.CultureInfo.InvariantCulture);
        var width = double.Parse(RequiredHeader(response, "X-SRA-Page-Width"),
            System.Globalization.CultureInfo.InvariantCulture);
        var height = double.Parse(RequiredHeader(response, "X-SRA-Page-Height"),
            System.Globalization.CultureInfo.InvariantCulture);
        return (await response.Content.ReadAsByteArrayAsync(cancellationToken), pageCount, width, height);
    }

    public Task<JsonElement> GetRegionReviewBlocksAsync(
        string paperId, int pageNumber, CancellationToken cancellationToken = default) =>
        GetJsonAsync<JsonElement>(
            $"api/v1/papers/{Uri.EscapeDataString(paperId)}/region-review/pages/{pageNumber}/blocks",
            cancellationToken);

    public async Task<JsonElement> PreviewPdfRegionAsync(
        string paperId, int pageNumber, double x0, double y0, double x1, double y1,
        bool manualOnly = false, CancellationToken cancellationToken = default)
    {
        using var response = await _http.PostAsJsonAsync(
            $"api/v1/papers/{Uri.EscapeDataString(paperId)}/region-review/pages/{pageNumber}/preview",
            new { bounds = new { x0, y0, x1, y1 }, manual_only = manualOnly },
            _jsonOptions, cancellationToken);
        return await ReadJsonAsync<JsonElement>(response, cancellationToken);
    }

    public async Task<JsonElement> ConfirmPdfRegionAsync(
        string paperId, string previewId, string correctedText, string note,
        CancellationToken cancellationToken = default)
    {
        using var response = await _http.PostAsJsonAsync(
            $"api/v1/papers/{Uri.EscapeDataString(paperId)}/region-review/confirm",
            new { preview_id = previewId, corrected_text = correctedText, researcher_note = note },
            _jsonOptions, cancellationToken);
        return await ReadJsonAsync<JsonElement>(response, cancellationToken);
    }

    public Task<JsonElement> GetPdfRegionReviewsAsync(
        string paperId, CancellationToken cancellationToken = default) =>
        GetJsonAsync<JsonElement>(
            $"api/v1/papers/{Uri.EscapeDataString(paperId)}/region-review/reviews",
            cancellationToken);

    public async Task<JsonElement> RevokePdfRegionReviewAsync(
        string paperId, string reviewId, CancellationToken cancellationToken = default)
    {
        using var response = await _http.PostAsync(
            $"api/v1/papers/{Uri.EscapeDataString(paperId)}/region-review/reviews/{Uri.EscapeDataString(reviewId)}/revoke",
            content: null, cancellationToken);
        return await ReadJsonAsync<JsonElement>(response, cancellationToken);
    }

    // SRA Region Review v4: authenticated local API bridge

    /// <summary>
    /// Create a new confirmed human revision; never change Docling evidence.
    /// </summary>
    public async Task<JsonElement> RevisePdfRegionReviewAsync(
        string paperId, string reviewId, int expectedRevision, string correctedText,
        string researcherNote, CancellationToken cancellationToken = default)
    {
        using var response = await _http.PostAsJsonAsync(
            $"api/v1/papers/{Uri.EscapeDataString(paperId)}/region-review/reviews/{Uri.EscapeDataString(reviewId)}/revise",
            new {
                expected_revision = expectedRevision,
                corrected_text = correctedText,
                researcher_note = researcherNote,
            },
            _jsonOptions, cancellationToken);
        return await ReadJsonAsync<JsonElement>(response, cancellationToken);
    }

    /// <summary>Retrieve a user-requested, local, read-only correction supplement.</summary>
    public Task<JsonElement> GetPdfRegionReviewPacketAsync(
        string paperId, CancellationToken cancellationToken = default) =>
        GetJsonAsync<JsonElement>(
            $"api/v1/papers/{Uri.EscapeDataString(paperId)}/region-review/packet",
            cancellationToken);

    // SRA Region Review v5: authenticated local API bridge

    /// <summary>Local preview only. Does NOT contact a Pro provider.</summary>
    public Task<JsonElement> PreviewReviewedComparisonAsync(
        string paperId, CancellationToken cancellationToken = default) =>
        GetJsonAsync<JsonElement>(
            $"api/v1/papers/{Uri.EscapeDataString(paperId)}/region-review/reanalysis/preview",
            cancellationToken);

    /// <summary>Runs exactly one user-approved, potentially billable Pro comparison.</summary>
    public async Task<JsonElement> RunReviewedComparisonAsync(
        string paperId, string snapshotDigest, bool externalConsent, bool costConsent,
        CancellationToken cancellationToken = default)
    {
        using var response = await _http.PostAsJsonAsync(
            $"api/v1/papers/{Uri.EscapeDataString(paperId)}/region-review/reanalysis/run",
            new {
                expected_snapshot_digest = snapshotDigest,
                approve_external_send = externalConsent,
                acknowledge_api_cost = costConsent,
            },
            _jsonOptions, cancellationToken);
        return await ReadJsonAsync<JsonElement>(response, cancellationToken);
    }

    /// <summary>List immutable historical reviewed-comparison cards.</summary>
    public Task<JsonElement> ListReviewedComparisonsAsync(
        string paperId, CancellationToken cancellationToken = default) =>
        GetJsonAsync<JsonElement>(
            $"api/v1/papers/{Uri.EscapeDataString(paperId)}/region-review/reanalysis/reports",
            cancellationToken);

    /// <summary>Read a historical comparison without calling a model.</summary>
    public Task<JsonElement> GetReviewedComparisonAsync(
        string paperId, string analysisId,
        CancellationToken cancellationToken = default) =>
        GetJsonAsync<JsonElement>(
            $"api/v1/papers/{Uri.EscapeDataString(paperId)}/region-review/reanalysis/reports/{Uri.EscapeDataString(analysisId)}",
            cancellationToken);

    /// <summary>Visual settings; independent of Lite/Pro cost-sensitive analysis.</summary>
    public Task<JsonElement> GetVisualSettingsAsync(CancellationToken cancellationToken = default) =>
        GetJsonAsync<JsonElement>("api/v1/settings/visual", cancellationToken);

    /// <summary>Save per-user formula/vision settings through protected storage.</summary>
    public async Task<JsonElement> SaveVisualSettingsAsync(
        bool formulaEnabled, bool visionEnabled, bool useProConnection,
        string? visionApiKey, string visionApiBaseUrl, string visionModel,
        CancellationToken cancellationToken = default)
    {
        using var response = await _http.PutAsJsonAsync(
            "api/v1/settings/visual",
            new
            {
                formula_enabled = formulaEnabled,
                vision_enabled = visionEnabled,
                use_pro_connection = useProConnection,
                vision_api_key = string.IsNullOrWhiteSpace(visionApiKey) ? null : visionApiKey.Trim(),
                vision_api_base_url = visionApiBaseUrl?.Trim() ?? "",
                vision_model = visionModel?.Trim() ?? "",
            },
            _jsonOptions,
            cancellationToken);
        return await ReadJsonAsync<JsonElement>(response, cancellationToken);
    }

    /// <summary>Local JPEG preview only; no remote model request or fee.</summary>
    public async Task<byte[]> GetFigurePreviewAsync(
        string paperId, string figureId,
        CancellationToken cancellationToken = default)
    {
        using var response = await _http.GetAsync(
            $"api/v1/papers/{Uri.EscapeDataString(paperId)}/figures/{Uri.EscapeDataString(figureId)}/preview",
            cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
        var data = await response.Content.ReadAsByteArrayAsync(cancellationToken);
        if (data.Length == 0 || data.Length > 3_000_000)
            throw new SraApiException("本地图片预览内容无效或过大。");
        return data;
    }

    /// <summary>Explicit, paid remote analysis for a single source-linked figure crop.</summary>
    public async Task<JsonElement> AnalyzeFigureAsync(
        string paperId, string figureId, CancellationToken cancellationToken = default)
    {
        using var response = await _http.PostAsJsonAsync(
            $"api/v1/papers/{Uri.EscapeDataString(paperId)}/figures/{Uri.EscapeDataString(figureId)}/analyze",
            new { approve_external_send = true },
            _jsonOptions,
            cancellationToken);
        return await ReadJsonAsync<JsonElement>(response, cancellationToken);
    }

    private async Task<string> GetTextAsync(string relativeUrl, CancellationToken cancellationToken)
    {
        using var response = await _http.GetAsync(relativeUrl, cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
        return await response.Content.ReadAsStringAsync(cancellationToken);
    }

    private async Task<T> GetJsonAsync<T>(string relativeUrl, CancellationToken cancellationToken)
    {
        using var response = await _http.GetAsync(relativeUrl, cancellationToken);
        return await ReadJsonAsync<T>(response, cancellationToken);
    }

    private async Task<T> ReadJsonAsync<T>(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        await EnsureSuccessAsync(response, cancellationToken);
        var value = await response.Content.ReadFromJsonAsync<T>(_jsonOptions, cancellationToken);
        return value ?? throw new SraApiException("SRA API returned an empty JSON response.");
    }

    private static async Task EnsureSuccessAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (response.IsSuccessStatusCode)
        {
            return;
        }
        var text = await response.Content.ReadAsStringAsync(cancellationToken);
        var detail = text;
        try
        {
            using var document = JsonDocument.Parse(text);
            if (document.RootElement.ValueKind == JsonValueKind.Object &&
                document.RootElement.TryGetProperty("detail", out var node) &&
                node.ValueKind == JsonValueKind.String)
            {
                detail = node.GetString() ?? text;
            }
        }
        catch (JsonException)
        {
        }
        throw new SraApiException($"SRA API {(int)response.StatusCode}: {detail}".Trim());
    }

    public void Dispose()
    {
        _http.Dispose();
        foreach (var folder in _temporaryPdfs)
        {
            try { Directory.Delete(folder, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        _temporaryPdfs.Clear();
    }
}

public sealed class SraApiException(string message) : Exception(message);

public sealed class SraJobCancelledException(string message) : Exception(message);
