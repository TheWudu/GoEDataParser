namespace GoEDataParser.Downloader.ConsumptionDownloader;

public record EcPod
{
    public string Pod { get; init; } = null!;
    public string Branch { get; init; } = null!;
    public bool Generation { get; init; }
}

public record PodDetailResponse
{
    public string MeterPointAdministrationNumber { get; init; } = null!;
    public List<PodContract> Contracts { get; init; } = [];
    public EnergyCommunityData EnergyCommunityData { get; init; } = null!;
}

public record PodContract
{
    public PodContractAccount ContractAccount { get; init; } = null!;
}

public record PodContractAccount
{
    public string ContractAccountNumber { get; init; } = null!;
}

public record EnergyCommunityData
{
    public List<EnergyCommunityTimeslice> Timeslices { get; init; } = [];
}

public record EnergyCommunityTimeslice
{
    public string EnergyCommunityId { get; init; } = null!;
    public string EnergyCommunityName { get; init; } = null!;
}
