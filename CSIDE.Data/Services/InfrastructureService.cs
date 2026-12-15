using CSIDE.Data.Models.Infrastructure;
using CSIDE.Data.Models.Shared;
using CSIDE.Data.Models.Surveys;
using Microsoft.EntityFrameworkCore;
using NetTopologySuite.Geometries;
using NodaTime;
using System.ComponentModel;
using System.Globalization;
using System.Linq.Expressions;
using System.Runtime.CompilerServices;

namespace CSIDE.Data.Services;

public class InfrastructureService(IDbContextFactory<ApplicationDbContext> contextFactory) : IInfrastructureService
{
    // Dictionary to map sort strings to property expressions for better performance
    private static readonly Dictionary<string, Expression<Func<InfrastructureItem, object>>> SortExpressions = new()
    {
        { "Id", x => x.Id },
        { "Parish", x => x.Parish == null ? string.Empty : x.Parish.Name },
        { "RouteId", x => x.RouteId ?? string.Empty },
        { "InfrastructureType", x => x.InfrastructureType == null ? string.Empty : x.InfrastructureType.Name },
    };
    public async Task<InfrastructureItem?> GetInfrastructureItemById(int id, CancellationToken ct = default)
    {
        await using var context = await contextFactory.CreateDbContextAsync(ct);
        return await context.Infrastructure.FindAsync([id], ct).ConfigureAwait(false);
    }
    public async Task<PagedResult<InfrastructureItem>> GetInfrastructureItemBySearchParameters(
        string? RouteId,
        string[]? ParishIds,
        string? ParishId,
        string? MaintenanceTeamId,
        string? InfrastructureTypeId,
        DateOnly? InstallationDateFrom,
        DateOnly? InstallationDateTo,
        string OrderBy = "Id",
        ListSortDirection OrderDirection = ListSortDirection.Descending,
        int PageNumber = 1,
        int PageSize = IInfrastructureService.DefaultPageSize,
        CancellationToken ct = default)
    {
        var take = PageSize < 1 ? ILandownerDepositService.DefaultPageSize : PageSize;
        var skip = PageNumber < 1 ? 0 : (PageNumber - 1) * take;
        await using var context = await contextFactory.CreateDbContextAsync(ct);
        var query = context.Infrastructure
            .AsNoTracking()
            .IgnoreAutoIncludes()
            .Include(i => i.InfrastructureType)
            .Include(i => i.Parish)
            .AsQueryable();

        query = ApplySearchFilters(query, RouteId, ParishIds, ParishId, MaintenanceTeamId, InfrastructureTypeId, InstallationDateFrom, InstallationDateTo);

        // Get total count before applying skip/take
        var totalCount = await query.CountAsync(cancellationToken: ct);

        query = ApplyOrdering(query, OrderBy, OrderDirection);

        var results = await query
                          .Skip(skip)
                          .Take(take)
                          .ToListAsync(cancellationToken: ct);

        return new PagedResult<InfrastructureItem>
        {
            TotalResults = totalCount,
            PageNumber = PageNumber,
            PageSize = take,
            Results = results
        };

    }
    private static IQueryable<InfrastructureItem> ApplyOrdering(IQueryable<InfrastructureItem> query, string orderBy, ListSortDirection orderDirection)
    {
        // Default fallback ordering
        if (string.IsNullOrWhiteSpace(orderBy) || !SortExpressions.TryGetValue(orderBy, out Expression<Func<InfrastructureItem, object>>? sortExpression))
        {
            return query.OrderByDescending(l => l.Id);
        }

        return orderDirection == ListSortDirection.Descending
            ? query.OrderByDescending(sortExpression).ThenByDescending(l => l.Id)
            : query.OrderBy(sortExpression).ThenBy(l => l.Id);
    }

    private static IQueryable<InfrastructureItem> ApplySearchFilters(
        IQueryable<InfrastructureItem> query,
        string? RouteId,
        string[]? ParishIds,
        string? ParishId,
        string? MaintenanceTeamId,
        string? InfrastructureTypeId,
        DateOnly? InstallationDateFrom,
        DateOnly? InstallationDateTo)
    {
        if (RouteId is not null)
        {
            query = query.Where(i => i.RouteId == RouteId.ToUpper());
        }
        if (ParishIds is not null && ParishIds.Length != 0)
        {
            var parsedParishIds = ParishIds
                .Where(id => int.TryParse(id, CultureInfo.InvariantCulture, out _))
                .Select(id => int.Parse(id, CultureInfo.InvariantCulture))
                .ToList();
            if (parsedParishIds.Count != 0)
            {
                query = query.Where(i => i.ParishId != null && parsedParishIds.Contains(i.ParishId.Value));
            }
        }
        else if (ParishId is not null && int.TryParse(ParishId, CultureInfo.InvariantCulture, out int parsedParishId))
        {
            query = query.Where(i => i.ParishId == parsedParishId);
        }
        if (MaintenanceTeamId is not null && int.TryParse(MaintenanceTeamId, CultureInfo.InvariantCulture, out int parsedAssignedToTeamId))
        {
            query = query.Where(j => j.MaintenanceTeamId == parsedAssignedToTeamId);
        }
        if (InfrastructureTypeId is not null && int.TryParse(InfrastructureTypeId, CultureInfo.InvariantCulture, out int parsedStatusId))
        {
            query = query.Where(i => i.InfrastructureTypeId == parsedStatusId);
        }
        if (InstallationDateFrom.HasValue)
        {
            query = query.Where(i => i.InstallationDate >= LocalDate.FromDateOnly(InstallationDateFrom!.Value));
        }
        if (InstallationDateTo.HasValue)
        {
            query = query.Where(i => i.InstallationDate < LocalDate.FromDateOnly(InstallationDateTo!.Value).PlusDays(1));
        }
        return query;
    }

    public async IAsyncEnumerable<DownloadableInfrastructureItemExportRow> GetDownloadableInfrastructureItemsBySearchParameters(
        string? RouteId,
        string[]? ParishIds,
        string? ParishId,
        string? MaintenanceTeamId,
        string? InfrastructureTypeId,
        DateOnly? InstallationDateFrom,
        DateOnly? InstallationDateTo,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        await using var context = await contextFactory.CreateDbContextAsync(ct);
        var query = context.Infrastructure
            .AsNoTracking()
            .IgnoreAutoIncludes()
            .AsQueryable();

        query = ApplySearchFilters(query, RouteId, ParishIds, ParishId, MaintenanceTeamId, InfrastructureTypeId, InstallationDateFrom, InstallationDateTo);

        var projectedQuery = query
            .OrderBy(i => i.Id)
            .Take(IInfrastructureService.MaxExportableRows)
            .Select(i => new DownloadableInfrastructureItemExportRow
            {
                Id = i.Id,
                InfrastructureTypeName = i.InfrastructureType != null ? i.InfrastructureType.Name : null,
                InfrastructureTypeIsBridge = i.InfrastructureType != null && i.InfrastructureType.IsBridge,
                Description = i.Description,
                InstallationDate = i.InstallationDate,
                Height = i.Height,
                Width = i.Width,
                Length = i.Length,
                Easting = i.Geom != null ? i.Geom.X : null,
                Northing = i.Geom != null ? i.Geom.Y : null,
                RouteId = i.RouteId,
                ParishName = i.Parish != null ? i.Parish.Name : null,
                MaintenanceTeamName = i.MaintenanceTeam != null ? i.MaintenanceTeam.Name : null,
                BeamMaterialName = i.BridgeDetails != null && i.BridgeDetails.BeamMaterial != null ? i.BridgeDetails.BeamMaterial.Name : null,
                BeamMaterialIsWood = i.BridgeDetails != null && i.BridgeDetails.BeamMaterial != null ? i.BridgeDetails.BeamMaterial.IsWood : null,
                NumBeamTimbers = i.BridgeDetails != null ? i.BridgeDetails.NumBeamTimbers : null,
                BeamTimbersSize = i.BridgeDetails != null ? i.BridgeDetails.BeamTimbersSize : null,
                DeckingMaterialName = i.BridgeDetails != null && i.BridgeDetails.DeckingMaterial != null ? i.BridgeDetails.DeckingMaterial.Name : null,
                DeckingMaterialIsWood = i.BridgeDetails != null && i.BridgeDetails.DeckingMaterial != null ? i.BridgeDetails.DeckingMaterial.IsWood : null,
                NumDeckingBoards = i.BridgeDetails != null ? i.BridgeDetails.NumDeckingBoards : null,
                DeckingBoardsSize = i.BridgeDetails != null ? i.BridgeDetails.DeckingBoardsSize : null,
                DeckingBoardsLength = i.BridgeDetails != null ? i.BridgeDetails.DeckingBoardsLength : null,
                HandrailMaterialName = i.BridgeDetails != null && i.BridgeDetails.HandrailMaterial != null ? i.BridgeDetails.HandrailMaterial.Name : null,
                HandrailMaterialIsWood = i.BridgeDetails != null && i.BridgeDetails.HandrailMaterial != null ? i.BridgeDetails.HandrailMaterial.IsWood : null,
                HandrailsInPlace = i.BridgeDetails != null ? i.BridgeDetails.HandrailsInPlace : null,
                HandrailTimbersSize = i.BridgeDetails != null ? i.BridgeDetails.HandrailTimbersSize : null,
                HandrailPostsMaterialName = i.BridgeDetails != null && i.BridgeDetails.HandrailPostsMaterial != null ? i.BridgeDetails.HandrailPostsMaterial.Name : null,
                HandrailPostsMaterialIsWood = i.BridgeDetails != null && i.BridgeDetails.HandrailPostsMaterial != null ? i.BridgeDetails.HandrailPostsMaterial.IsWood : null,
                NumHandrailPostsTimbers = i.BridgeDetails != null ? i.BridgeDetails.NumHandrailPostsTimbers : null,
                HandrailPostsTimbersSize = i.BridgeDetails != null ? i.BridgeDetails.HandrailPostsTimbersSize : null,
                BankSeatMaterialName = i.BridgeDetails != null && i.BridgeDetails.BankSeatMaterial != null ? i.BridgeDetails.BankSeatMaterial.Name : null,
                AntiSlipInstalled = i.BridgeDetails != null ? i.BridgeDetails.AntiSlipInstalled : null,
                GateInstalled = i.BridgeDetails != null ? i.BridgeDetails.GateInstalled : null,
                StileInstalled = i.BridgeDetails != null ? i.BridgeDetails.StileInstalled : null,
                RampInstalled = i.BridgeDetails != null ? i.BridgeDetails.RampInstalled : null,
                StepsInstalled = i.BridgeDetails != null ? i.BridgeDetails.StepsInstalled : null,
                BeamConditionName = i.BridgeDetails != null && i.BridgeDetails.BeamCondition != null ? i.BridgeDetails.BeamCondition.Name : null,
                DeckingConditionName = i.BridgeDetails != null && i.BridgeDetails.DeckingCondition != null ? i.BridgeDetails.DeckingCondition.Name : null,
                HandrailConditionName = i.BridgeDetails != null && i.BridgeDetails.HandrailCondition != null ? i.BridgeDetails.HandrailCondition.Name : null,
                HandrailPostsConditionName = i.BridgeDetails != null && i.BridgeDetails.HandrailPostsCondition != null ? i.BridgeDetails.HandrailPostsCondition.Name : null,
                BankSeatConditionName = i.BridgeDetails != null && i.BridgeDetails.BankSeatCondition != null ? i.BridgeDetails.BankSeatCondition.Name : null,
                Overgrown = i.BridgeDetails != null ? i.BridgeDetails.Overgrown : null,
                SignsOfBankErosion = i.BridgeDetails != null ? i.BridgeDetails.SignsOfBankErosion : null,
                SeriouslyEroded = i.BridgeDetails != null ? i.BridgeDetails.SeriouslyEroded : null,
                HighUsage = i.BridgeDetails != null ? i.BridgeDetails.HighUsage : null,
                CoverBoardsInPlace = i.BridgeDetails != null ? i.BridgeDetails.CoverBoardsInPlace : null
            });

        await foreach (var row in projectedQuery.AsAsyncEnumerable().WithCancellation(ct))
        {
            yield return row;
        }
    }

    public async Task<ICollection<InfrastructureItem>> GetInfrastructureItemsByRouteId(string routeId, CancellationToken ct = default)
    {
        await using var context = await contextFactory.CreateDbContextAsync(ct);
        return await context.Infrastructure
            .Where(i => i.RouteId == routeId)
            .ToArrayAsync(ct)
            .ConfigureAwait(false);
    }

    public async Task<BridgeSurvey?> GetBridgeSurveyById(int SurveyId, CancellationToken ct = default)
    {
        await using var context = await contextFactory.CreateDbContextAsync(ct);
        return await context.BridgeSurveys
            .FirstOrDefaultAsync(s => s.Id == SurveyId,cancellationToken: ct)
            .ConfigureAwait(false);
    }

    public async Task<PagedResult<BridgeSurveyListViewModel>> GetBridgeSurveysPage(
        SurveyStatus[] statuses, string? surveyorId, int[] maintenanceTeamIds,
        string? orderBy, ListSortDirection orderDirection, int pageNumber, int pageSize, CancellationToken ct = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(pageNumber);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(pageSize);

        await using var context = await contextFactory.CreateDbContextAsync(ct);
        var query = context.BridgeSurveys
            .AsNoTracking()
            .IgnoreAutoIncludes()
            .Where(s => statuses.Contains(s.Status));

        if (surveyorId is not null)
        {
            query = query.Where(s => s.SurveyorId == surveyorId);
        }

        if (maintenanceTeamIds.Length > 0)
        {
            query = query.Where(s => s.Infrastructure != null && s.Infrastructure.MaintenanceTeamId.HasValue
                && maintenanceTeamIds.Contains(s.Infrastructure.MaintenanceTeamId.Value));
        }

        var totalCount = await query.CountAsync(ct).ConfigureAwait(false);
        var lastPage = totalCount == 0 ? 1 : (totalCount - 1) / pageSize + 1;
        pageNumber = Math.Min(pageNumber, lastPage);
        var results = totalCount == 0 ? [] : await ApplyBridgeSurveyOrdering(
                query.Select(s => new BridgeSurveyListViewModel
                {
                    Id = s.Id,
                    InfrastructureItemId = s.InfrastructureItemId,
                    ParishName = s.Infrastructure != null && s.Infrastructure.Parish != null ? s.Infrastructure.Parish.Name : null,
                    MaintenanceTeamName = s.Infrastructure != null && s.Infrastructure.MaintenanceTeam != null ? s.Infrastructure.MaintenanceTeam.Name : null,
                    SurveyorName = s.SurveyorName,
                    StartDate = s.StartDate,
                    EndDate = s.EndDate,
                    Status = s.Status,
                }), orderBy, orderDirection)
            .Skip((pageNumber - 1) * pageSize)
            .Take(pageSize)
            .ToArrayAsync(ct)
            .ConfigureAwait(false);

        return new PagedResult<BridgeSurveyListViewModel>
        {
            Results = results,
            TotalResults = totalCount,
            PageNumber = pageNumber,
            PageSize = pageSize,
        };
    }

    private static IOrderedQueryable<BridgeSurveyListViewModel> ApplyBridgeSurveyOrdering(
        IQueryable<BridgeSurveyListViewModel> query, string? orderBy, ListSortDirection direction)
    {
        var descending = direction == ListSortDirection.Descending;
        IOrderedQueryable<BridgeSurveyListViewModel> Order<TKey>(Expression<Func<BridgeSurveyListViewModel, TKey>> key) =>
            descending ? query.OrderByDescending(key) : query.OrderBy(key);

        return orderBy switch
        {
            nameof(BridgeSurveyListViewModel.Id) => Order(s => s.Id),
            nameof(BridgeSurveyListViewModel.ParishName) => Order(s => s.ParishName ?? string.Empty).ThenBy(s => s.Id),
            nameof(BridgeSurveyListViewModel.MaintenanceTeamName) => Order(s => s.MaintenanceTeamName ?? string.Empty).ThenBy(s => s.Id),
            nameof(BridgeSurveyListViewModel.SurveyorName) => Order(s => s.SurveyorName ?? string.Empty).ThenBy(s => s.Id),
            nameof(BridgeSurveyListViewModel.StartDate) => Order(s => s.StartDate).ThenBy(s => s.Id),
            nameof(BridgeSurveyListViewModel.EndDate) => (descending
                ? query.OrderByDescending(s => s.EndDate.HasValue).ThenByDescending(s => s.EndDate)
                : query.OrderBy(s => s.EndDate.HasValue).ThenBy(s => s.EndDate)).ThenBy(s => s.Id),
            // PostgreSQL's native enum ordering differs from the C# enum ordering used by the grid.
            nameof(BridgeSurveyListViewModel.Status) => Order(s => s.Status == SurveyStatus.Incomplete ? 0
                : s.Status == SurveyStatus.Completed ? 1 : s.Status == SurveyStatus.Verified ? 2 : 3).ThenBy(s => s.Id),
            _ => query.OrderBy(s => s.Id),
        };
    }

    public async Task<ICollection<BridgeSurvey>> GetValidatedBridgeSurveysByInfrastructureItemId(int infrastructureItemId, CancellationToken ct = default)
    {
        await using var context = await contextFactory.CreateDbContextAsync(ct);
        return await context.BridgeSurveys
            .Where(s => s.InfrastructureItemId == infrastructureItemId && s.Status == SurveyStatus.Verified)
            .IgnoreAutoIncludes()
            .Include(s => s.Infrastructure)
            .ThenInclude(i => i!.Parish)
            .ToArrayAsync(ct)
            .ConfigureAwait(false);
    }
    
    public async Task<IReadOnlyCollection<InfrastructureItem>> GetNearbyInfrastructure(Geometry geometry, int distance, CancellationToken ct = default)
    {
        await using var context = await contextFactory.CreateDbContextAsync(ct);
        return await context.Infrastructure
                    .Where(i => i.Geom!.IsWithinDistance(geometry, distance))
                    .OrderBy(i => i.Geom!.Distance(geometry))
                    .ToArrayAsync(ct);
    }
    
    public async Task<ICollection<BridgeWithDistance>> GetNearbyBridges(PointGeometryResult transformedPoint, int distance, CancellationToken ct = default)
    {
        await using var context = await contextFactory.CreateDbContextAsync(ct);
        return await context.Infrastructure
            .IgnoreAutoIncludes()
            .Include(i => i.InfrastructureType)
            .Where(i => (i.InfrastructureType != null && i.InfrastructureType.IsBridge) && i.Geom != null && i.Geom.IsWithinDistance(transformedPoint.Geom, distance))
            .OrderBy(i => i.Geom!.Distance(transformedPoint.Geom))
            .Select(i => new BridgeWithDistance(i, i.Geom!.Distance(transformedPoint.Geom)))
            .ToArrayAsync(ct)
            .ConfigureAwait(false);
    }
    public async Task<ICollection<InfrastructureType>> GetInfrastructureTypeOptions(CancellationToken ct = default)
    {
        await using var context = await contextFactory.CreateDbContextAsync(ct);
        return await context.InfrastructureTypes.OrderBy(n => n.Name)
            .ToArrayAsync(ct)
            .ConfigureAwait(false);
    }
    public async Task<ICollection<Material>> GetBridgeSurveyMaterialOptions(CancellationToken ct = default)
    {
        await using var context = await contextFactory.CreateDbContextAsync(ct);
        return await context.Materials.ToArrayAsync(ct).ConfigureAwait(false);
    }
    public async Task<ICollection<Condition>> GetBridgeSurveyConditionOptions(CancellationToken ct = default)
    {
        await using var context = await contextFactory.CreateDbContextAsync(ct);
        return await context.Conditions.ToArrayAsync(ct).ConfigureAwait(false);
    }

    public async Task<InfrastructureItem> CreateInfrastructureItem(InfrastructureItem infraItem, CancellationToken ct = default)
    {
        await using var context = await contextFactory.CreateDbContextAsync(ct);
        context.Infrastructure.Add(infraItem);
        await context.SaveChangesAsync(ct).ConfigureAwait(false);
        return infraItem;
    }

    public async Task<BridgeSurvey> CreateBridgeSurveyForInfrastructureItem(int infrastructureItemId, CancellationToken ct = default)
    {
        var newSurvey = new Data.Models.Surveys.BridgeSurvey
        {
            InfrastructureItemId = infrastructureItemId,
        };
        await using var context = await contextFactory.CreateDbContextAsync(ct);
        context.BridgeSurveys.Add(newSurvey);
        await context.SaveChangesAsync(ct).ConfigureAwait(false);
        return newSurvey;
;
    }

    public async Task<InfrastructureItem> UpdateInfrastructureItem(InfrastructureItem infraItem, CancellationToken ct = default)
    {
        //get the existing job to enable the smarter change tracker.
        //Without this, all properties are identified as tracked, since
        //the DbContext is different from when the entity was queried
        await using var context = await contextFactory.CreateDbContextAsync(ct);
        var existingInfra = await context.Infrastructure
            .FindAsync([infraItem.Id], cancellationToken: ct)
            .ConfigureAwait(false)
            ?? throw new Exception($"Infrastructure Item being edited (ID: {infraItem.Id}) was not found prior to updating");

        // Store the original version for concurrency checking
        uint originalVersion = infraItem.Version;
        // Update values
        context.Entry(existingInfra).CurrentValues.SetValues(infraItem);
        // Restore original version to ensure concurrency check works
        context.Entry(existingInfra).Property(j => j.Version).OriginalValue = originalVersion;

        if (existingInfra.InfrastructureType is not null && existingInfra.InfrastructureType.IsBridge && infraItem.BridgeDetails is not null)
        {
            var existingBridgeDetails = await context.InfrastructureBridgeDetails.Where(i => i.InfrastructureId == infraItem.Id).FirstOrDefaultAsync(ct);
            if (existingBridgeDetails is not null)
            {
                context.Entry(existingBridgeDetails).CurrentValues.SetValues(infraItem.BridgeDetails);
            }
            else
            {
                infraItem.BridgeDetails.InfrastructureId = infraItem.Id;
                context.Add(infraItem.BridgeDetails);
            }
        }
        if (existingInfra.InfrastructureType is not null && !existingInfra.InfrastructureType.IsBridge)
        {
            //delete the linked bridge details
            var existingBridgeDetails = await context.InfrastructureBridgeDetails.Where(i => i.InfrastructureId == infraItem.Id)
                .FirstOrDefaultAsync(cancellationToken: ct)
                .ConfigureAwait(false);
            if (existingBridgeDetails is not null)
            {
                context.Remove(existingBridgeDetails);
            }
        }
        await context.SaveChangesAsync(ct).ConfigureAwait(false);

        return infraItem;
    }

    public async Task<BridgeSurvey> UpdateBridgeSurvey(int SurveyId, BridgeSurvey survey, CancellationToken ct = default)
    {
        //get the existing job to enable the smarter change tracker.
        //Without this, all properties are identified as tracked, since
        //the DbContext is different from when the entity was queried
        await using var context = await contextFactory.CreateDbContextAsync(ct);
        var existingSurvey = await context.BridgeSurveys
            .IgnoreAutoIncludes()
            .Where(s => s.Id == SurveyId)
            .FirstAsync(cancellationToken: ct)
            ?? throw new Exception($"Survey being edited (ID: {SurveyId}) was not found prior to updating");
        context.Entry(existingSurvey).CurrentValues.SetValues(survey);

        await context.SaveChangesAsync(ct).ConfigureAwait(continueOnCapturedContext: false);
        return survey;
    }
    public async Task<InfrastructureItem> AddMediaToInfrastructureItem(InfrastructureItem infraItem, List<Media> UploadedMedia, CancellationToken ct = default)
    {
        await using var context = await contextFactory.CreateDbContextAsync(ct);
        context.Attach(infraItem);
        foreach (Media media in UploadedMedia)
        {
            infraItem.InfrastructureMedia.Add(new InfrastructureMedia
            {
                InfrastructureItemId = infraItem.Id,
                Media = media,
            });
        }
        await context.SaveChangesAsync(ct).ConfigureAwait(false);
        return infraItem;

    }

    public async Task<Survey> AddMediaToSurvey(Survey survey, List<Media> UploadedMedia, CancellationToken ct = default)
    {
        await using var context = await contextFactory.CreateDbContextAsync(ct);
        context.Attach(survey);
        foreach (Media media in UploadedMedia)
        {
            survey.SurveyMedia.Add(new SurveyMedia
            {
                SurveyId = survey.Id,
                Media = media,
            });
        }
        await context.SaveChangesAsync(ct).ConfigureAwait(false);
        return survey;

    }

    public async Task<bool> InfrastructureItemExists(int id, CancellationToken ct = default)
    {
        await using var context = await contextFactory.CreateDbContextAsync(ct);
        return await context.Infrastructure
            .AnyAsync(o => o.Id == id, ct)
            .ConfigureAwait(false);
    }
}
