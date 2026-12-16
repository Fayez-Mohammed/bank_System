using Bank.Services.Helpers;
using Bank.Services.Interfaces;
using Bank.Shared.DTOs;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using System.Security.Claims;

namespace Bank.API.Controllers;

[ApiController]
[Route("api/super-admin")]
[Authorize(Roles = "SuperAdmin")]
public class SuperAdminFilesController : ControllerBase
{
    private readonly IDataFileService _dataFileService;
    private readonly ICheckFileService _checkFileService;
    private readonly ILogger<SuperAdminFilesController> _logger;

    public SuperAdminFilesController(
        IDataFileService dataFileService,
        ICheckFileService checkFileService,
        ILogger<SuperAdminFilesController> logger)
    {
        _dataFileService = dataFileService;
        _checkFileService = checkFileService;
        _logger = logger;
    }

    private Guid CurrentUserId => Guid.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!);

    /// <summary>Downloads any data file as Excel (SuperAdmin bypasses group ownership restrictions).</summary>
    [HttpGet("data-files/{dataFileId:guid}/download")]
    [Produces("application/octet-stream", "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet")]
    [ProducesResponseType(typeof(FileResult), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status409Conflict)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status500InternalServerError)]
    public async Task<IActionResult> DownloadDataFile(Guid dataFileId, CancellationToken cancellationToken)
    {
        try
        {
            var (stream, contentType, fileName) = await _dataFileService.DownloadAsync(dataFileId, CurrentUserId, cancellationToken);
            return File(stream, contentType, fileName);
        }
        catch (KeyNotFoundException ex)
        {
            _logger.LogWarning(ex, "SuperAdmin download failed for DataFile {DataFileId}", dataFileId);
            return NotFound(ApiResponse<object>.Fail(ex.Message));
        }
        catch (UnauthorizedAccessException ex)
        {
            _logger.LogWarning(ex, "SuperAdmin download unauthorized for DataFile {DataFileId}", dataFileId);
            return StatusCode(StatusCodes.Status403Forbidden, ApiResponse<object>.Fail(ex.Message, null, StatusCodes.Status403Forbidden));
        }
        catch (DataFileExportException ex)
        {
            _logger.LogWarning(ex, "SuperAdmin download rejected for DataFile {DataFileId}", dataFileId);
            return StatusCode(StatusCodes.Status409Conflict, ApiResponse<object>.Fail(ex.Message, null, StatusCodes.Status409Conflict));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "SuperAdmin download failed unexpectedly for DataFile {DataFileId}", dataFileId);
            return StatusCode(StatusCodes.Status500InternalServerError,
                ApiResponse<object>.Fail("حصل فشل أثناء تجهيز الملف للتحميل. حاول تاني.", null, StatusCodes.Status500InternalServerError));
        }
    }

    /// <summary>Downloads any check file as Excel (SuperAdmin bypasses group/uploader scope).</summary>
    [HttpGet("check-files/{checkFileId:guid}/download")]
    [ProducesResponseType(typeof(FileContentResult), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> DownloadCheckFile(Guid checkFileId, CancellationToken cancellationToken)
    {
        try
        {
            var (fileBytes, fileName) = await _checkFileService.ExportAsync(checkFileId, CurrentUserId, cancellationToken);
            return File(fileBytes, "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", fileName);
        }
        catch (KeyNotFoundException ex)
        {
            return NotFound(ApiResponse<object>.Fail(ex.Message));
        }
        catch (UnauthorizedAccessException ex)
        {
            return NotFound(ApiResponse<object>.Fail(ex.Message));
        }
    }
}
