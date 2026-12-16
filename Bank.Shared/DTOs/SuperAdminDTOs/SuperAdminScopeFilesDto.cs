using Bank.Shared.DTOs.CheckFileDTos;
using Bank.Shared.DTOs.DataFileDTOs;

namespace Bank.Shared.DTOs.SuperAdminDTOs;

public record SuperAdminScopeFilesDto(
    DataFilesListResponseDto DataFiles,
    List<CheckFileSummaryDto> CheckFiles);
