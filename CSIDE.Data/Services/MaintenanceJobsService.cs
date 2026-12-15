using CSIDE.Data.Models.Infrastructure;
using CSIDE.Data.Models.Maintenance;
using CSIDE.Data.Models.Shared;
using CSIDE.Data.Validators.Maintenance;
using CSIDE.Shared.Options;
using CSIDE.Shared.Properties;
using FluentValidation;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NetTopologySuite.Geometries;
using NodaTime;
using System.ComponentModel;
using System.Globalization;
using System.Linq.Expressions;
using System.Net;
using System.Runtime.CompilerServices;

namespace CSIDE.Data.Services;

public class MaintenanceJobsService(IDbContextFactory<ApplicationDbContext> contextFactory,
                                    IOptions<CSIDEOptions> csideOptions,
                                    IRightsOfWayService rightsOfWayService,
                                    ISharedDataService sharedDataService,
                                    IGovNotifyEmailSender emailSender,
                                    INotificationsService notificationsService,
                                    IStringLocalizer<Resources> localizer,
                                    ILogger<MaintenanceJobsService> logger) : IMaintenanceJobsService
{
    // Dictionary to map sort strings to property expressions for better performance
    private static readonly Dictionary<string, Expression<Func<Job, object>>> SortExpressions = new()
    {
        { "Id", x => x.Id },
        { "RouteId", x => x.RouteId ?? string.Empty },
        { "LogDate", x => x.LogDate ?? Instant.MinValue },
        { "Parish", x => x.Parish == null ? string.Empty : x.Parish.Name },
        { "JobPriority", x => x.JobPriority == null ? int.MaxValue : x.JobPriority.SortOrder },
        { "JobStatus", x=> x.JobStatus == null ? string.Empty : x.JobStatus.Description }
    };

    public async Task<IReadOnlyCollection<Job>> GetMaintenanceJobs(CancellationToken ct = default)
    {
        await using var context = await contextFactory.CreateDbContextAsync(ct);
        return await context.MaintenanceJobs
            .AsNoTracking()
            .ToListAsync(ct)
            .ConfigureAwait(false);
    }

    public async Task<Job?> GetMaintenanceJobById(int id, CancellationToken ct = default)
    {
        await using var context = await contextFactory.CreateDbContextAsync(ct);
        return await context.MaintenanceJobs
            .FirstOrDefaultAsync(j => j.Id == id, ct)
            .ConfigureAwait(false);
    }

    public async Task<PagedResult<Job>> GetMaintenanceJobsBySearchParameters(
        string? RouteId,
        string[]? ParishIds,
        string? ParishId,
        string? AssignedToTeamId,
        string? JobPriorityId,
        bool? IsComplete,
        string? JobStatusId,
        string[]? ProblemTypeIds,
        DateOnly? LogDateFrom,
        DateOnly? LogDateTo,
        DateOnly? CompletedDateFrom,
        DateOnly? CompletedDateTo,
        string OrderBy = "Id",
        ListSortDirection OrderDirection = ListSortDirection.Descending,
        int PageNumber = 1,
        int PageSize = IMaintenanceJobsService.DefaultPageSize,
        CancellationToken ct = default)
    {
        var take = PageSize < 1 ? IMaintenanceJobsService.DefaultPageSize : PageSize;
        var skip = PageNumber < 1 ? 0 : (PageNumber - 1) * take;
        await using var context = await contextFactory.CreateDbContextAsync(ct);
        var query = context.MaintenanceJobs
            .AsNoTracking()
            .IgnoreAutoIncludes()
            .Include(j => j.JobPriority)
            .Include(j => j.JobStatus)
            .Include(j => j.MaintenanceTeam)
            .Include(j => j.Parish)
            .AsQueryable();

        if (RouteId is not null)
        {
            query = query.Where(j => j.RouteId == RouteId.ToUpper());
        }

        query = ApplySearchFilters(query,
                                   ParishIds,
                                   ParishId,
                                   AssignedToTeamId,
                                   JobPriorityId,
                                   IsComplete,
                                   JobStatusId,
                                   ProblemTypeIds,
                                   LogDateFrom,
                                   LogDateTo,
                                   CompletedDateFrom,
                                   CompletedDateTo);

        // Get total count before applying skip/take
        var totalCount = await query.CountAsync(cancellationToken: ct);

        query = ApplyOrdering(query, OrderBy, OrderDirection);

        var results = await query
                          .Skip(skip)
                          .Take(take)
                          .ToListAsync(cancellationToken: ct);

        return new PagedResult<Job>
        {
            TotalResults = totalCount,
            PageNumber = PageNumber,
            PageSize = take,
            Results = results
        };
    }

    private static IQueryable<Job> ApplyOrdering(IQueryable<Job> query, string orderBy, ListSortDirection orderDirection)
    {
        // Default fallback ordering
        if (string.IsNullOrWhiteSpace(orderBy) || !SortExpressions.TryGetValue(orderBy, out Expression<Func<Job, object>>? sortExpression))
        {
            return query.OrderByDescending(l => l.LogDate).ThenByDescending(l => l.Id);
        }

        return orderDirection == ListSortDirection.Descending
            ? query.OrderByDescending(sortExpression).ThenByDescending(l => l.Id)
            : query.OrderBy(sortExpression).ThenBy(l => l.Id);
    }

    private static IQueryable<Job> ApplySearchFilters(
        IQueryable<Job> query,
        string[]? ParishIds,
        string? ParishId,
        string? AssignedToTeamId,
        string? JobPriorityId,
        bool? IsComplete,
        string? JobStatusId,
        string[]? ProblemTypeIds,
        DateOnly? LogDateFrom,
        DateOnly? LogDateTo,
        DateOnly? CompletedDateFrom,
        DateOnly? CompletedDateTo)
    {
        if (ParishIds is not null && ParishIds.Length != 0)
        {
            var parsedParishIds = ParishIds
                .Where(id => int.TryParse(id, CultureInfo.InvariantCulture, out _))
                .Select(id => int.Parse(id, CultureInfo.InvariantCulture))
                .ToList();
            if (parsedParishIds.Count != 0)
            {
                query = query.Where(j => j.ParishId != null && parsedParishIds.Contains(j.ParishId.Value));
            }

        }
        else if (ParishId is not null && int.TryParse(ParishId, CultureInfo.InvariantCulture, out int parsedParishId))
        {
            query = query.Where(j => j.ParishId == parsedParishId);
        }
        if (AssignedToTeamId is not null && int.TryParse(AssignedToTeamId, CultureInfo.InvariantCulture, out int parsedAssignedToTeamId))
        {
            query = query.Where(j => j.MaintenanceTeamId == parsedAssignedToTeamId);
        }
        if (JobPriorityId is not null && int.TryParse(JobPriorityId, CultureInfo.InvariantCulture, out int parsedPriorityId))
        {
            query = query.Where(j => j.JobPriorityId == parsedPriorityId);
        }
        if (ProblemTypeIds is not null && ProblemTypeIds.Length != 0)
        {
            var parsedProblemTypeIds = ProblemTypeIds
                .Select(id => (Parsed: int.TryParse(id, CultureInfo.InvariantCulture, out int value), Value: value))
                .Where(result => result.Parsed)
                .Select(result => result.Value)
                .ToList();
            if (parsedProblemTypeIds.Count != 0)
            {
                query = query.Where(j => j.ProblemTypes.Any(pt => parsedProblemTypeIds.Contains(pt.ProblemTypeId)));
            }
        }
        if (IsComplete.HasValue)
        {
            query = query.Where(j => j.JobStatus != null && j.JobStatus.IsComplete == IsComplete.Value);
        }
        else
        {
            if (JobStatusId is not null && int.TryParse(JobStatusId, CultureInfo.InvariantCulture, out int parsedStatusId))
            {
                query = query.Where(j => j.JobStatusId == parsedStatusId);
            }
        }

        if (LogDateFrom.HasValue)
        {
            query = query.Where(j => j.LogDate >= ConvertDateToInstant(LogDateFrom!.Value));
        }
        if (LogDateTo.HasValue)
        {
            query = query.Where(j => j.LogDate < ConvertDateToInstant(LogDateTo!.Value).Plus(Duration.FromDays(1)));
        }
        if (CompletedDateFrom.HasValue)
        {
            query = query.Where(j => j.CompletionDate >= NodaTime.LocalDate.FromDateOnly(CompletedDateFrom!.Value));
        }

        if (CompletedDateTo.HasValue)
        {
            query = query.Where(j => j.CompletionDate < NodaTime.LocalDate.FromDateOnly(CompletedDateTo!.Value).PlusDays(1));
        }

        return query;
    }

    public async IAsyncEnumerable<DownloadableMaintenanceJobExportRow> GetDownloadableMaintenanceJobsBySearchParameters(
        string? RouteId,
        string[]? ParishIds,
        string? ParishId,
        string? AssignedToTeamId,
        string? JobPriorityId,
        bool? IsComplete,
        string? JobStatusId,
        string[]? ProblemTypeIds,
        DateOnly? LogDateFrom,
        DateOnly? LogDateTo,
        DateOnly? CompletedDateFrom,
        DateOnly? CompletedDateTo,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        await using var context = await contextFactory.CreateDbContextAsync(ct);
        var query = context.MaintenanceJobs
            .AsNoTracking()
            .IgnoreAutoIncludes()
            .AsQueryable();

        if (RouteId is not null)
        {
            query = query.Where(j => j.RouteId == RouteId.ToUpper());
        }

        query = ApplySearchFilters(query,
                                   ParishIds,
                                   ParishId,
                                   AssignedToTeamId,
                                   JobPriorityId,
                                   IsComplete,
                                   JobStatusId,
                                   ProblemTypeIds,
                                   LogDateFrom,
                                   LogDateTo,
                                   CompletedDateFrom,
                                   CompletedDateTo);

        var projectedQuery = query
            .OrderByDescending(r => r.LogDate)
            .ThenByDescending(r => r.Id)
            .Take(IMaintenanceJobsService.MaxExportableRows)
            .Select(j => new DownloadableMaintenanceJobExportRow
            {
                Id = j.Id,
                LogDate = j.LogDate,
                ProblemDescription = j.ProblemDescription,
                CompletionDate = j.CompletionDate,
                WorkDone = j.WorkDone,
                LoggedByName = j.LoggedByName,
                JobPriorityDescription = j.JobPriority != null ? j.JobPriority.Description : null,
                Easting = j.Geom != null ? j.Geom.X : null,
                Northing = j.Geom != null ? j.Geom.Y : null,
                JobStatusDescription = j.JobStatus != null ? j.JobStatus.Description : null,
                DuplicateJobId = j.DuplicateJobId,
                RouteId = j.RouteId,
                MaintenanceTeamName = j.MaintenanceTeam != null ? j.MaintenanceTeam.Name : null,
                ParishName = j.Parish != null ? j.Parish.Name : null,
                ProblemTypeNames = j.ProblemTypes
                    .Where(p => p.ProblemType != null)
                    .Select(p => p.ProblemType!.Name)
                    .ToList()
            });

        await foreach (var row in projectedQuery.AsAsyncEnumerable().WithCancellation(ct))
        {
            yield return row;
        }
    }

    public async Task<IReadOnlyCollection<Team?>> GetMaintenanceTeamForUser(string userId, CancellationToken ct = default)
    {
        await using var context = await contextFactory.CreateDbContextAsync(ct);
        return await context.MaintenanceTeamUsers
            .AsNoTracking()
            .Where(tu => tu.UserId == userId)
            .Select(tu => tu.Team)
            .ToListAsync(ct)
            .ConfigureAwait(false);
    }

    public async Task<IReadOnlyCollection<int>> GetMaintenanceTeamIdsForUser(string userId, CancellationToken ct = default)
    {
        await using var context = await contextFactory.CreateDbContextAsync(ct);
        return await context.MaintenanceTeamUsers
            .AsNoTracking()
            .Where(tu => tu.UserId == userId)
            .Select(tu => tu.TeamId)
            .Distinct()
            .ToListAsync(ct)
            .ConfigureAwait(false);
    }

    public async Task<IReadOnlyCollection<RecentJobViewModel>> GetRecentIncompleteJobsForTeam(List<int> teamId, int maxResults = 5, CancellationToken ct = default)
    {
        await using var context = await contextFactory.CreateDbContextAsync(ct);
        var jobs = await context.MaintenanceJobs
            .AsNoTracking()
            .IgnoreAutoIncludes()
            .Where(j => j.MaintenanceTeamId != null && teamId.Contains(j.MaintenanceTeamId.Value))
            .Where(job => job.JobStatus != null && !job.JobStatus.IsComplete)
            .OrderByDescending(j => j.LogDate)
            .Take(maxResults)
            .Select(j => new
            {
                j.Id,
                j.LogDate,
                j.ProblemDescription
            })
            .ToListAsync(ct)
            .ConfigureAwait(false);

        return jobs
            .Select(j => new RecentJobViewModel
            {
                Id = j.Id,
                LogDate = j.LogDate?.ToDateTimeUtc(),
                ProblemDescription = j.ProblemDescription
            })
            .ToList();
    }

    public async Task<IReadOnlyCollection<RecentJobViewModel>> GetRecentIncompleteJobsForAllTeams(int maxResults = 5, CancellationToken ct = default)
    {
        await using var context = await contextFactory.CreateDbContextAsync(ct);
        var jobs = await context.MaintenanceJobs
            .AsNoTracking()
            .IgnoreAutoIncludes()
            .Where(job => job.JobStatus != null && !job.JobStatus.IsComplete)
            .OrderByDescending(j => j.LogDate)
            .Take(maxResults)
            .Select(j => new
            {
                j.Id,
                j.LogDate,
                j.ProblemDescription
            })
            .ToListAsync(ct)
            .ConfigureAwait(false);

        return jobs
            .Select(j => new RecentJobViewModel
            {
                Id = j.Id,
                LogDate = j.LogDate?.ToDateTimeUtc(),
                ProblemDescription = j.ProblemDescription
            })
            .ToList();
    }

    public async Task<Job> CreateMaintenanceJob(Job job, IList<int> selectedProblemTypes, CancellationToken ct = default)
    {
        if (!string.IsNullOrEmpty(job.ProblemDescription))
        {
            var containsHarmfulContent = await sharedDataService.DoesTextContainHarmfulContent(job.ProblemDescription, ct);
            job.RedactedProblemDescription = containsHarmfulContent ? "[Hidden due to potentially inappropriate content]" : await sharedDataService.RedactPII(job.ProblemDescription, ct);
        }
        await using var context = await contextFactory.CreateDbContextAsync(ct);
        context.MaintenanceJobs.Add(job);

        await context.SaveChangesAsync(ct).ConfigureAwait(false);
        await UpdateMaintenanceProblemTypes(selectedProblemTypes, job, context);
        await context.SaveChangesAsync(ct).ConfigureAwait(false);

        return job;
    }

    public async Task<ICollection<JobInfrastructure>> GetLinkedInfrastructureForJob(int jobId, CancellationToken ct = default)
    {
        await using var context = await contextFactory.CreateDbContextAsync(ct);
        return await context.MaintenanceJobInfrastructure
            .AsNoTracking()
            .Where(ji => ji.JobId == jobId)
            .ToListAsync(ct)
            .ConfigureAwait(false);
    }

    public async Task<Job?> UpdateMaintenanceJob(int id, Job job, IList<int> selectedProblemTypes, CancellationToken ct = default)
    {
        await using var context = await contextFactory.CreateDbContextAsync(ct);
        var existingJob = await context.MaintenanceJobs.Include(j => j.JobStatus).Where(j => j.Id == id).SingleAsync(ct)
                           ?? throw new Exception($"Maintenance job being edited (ID: {id}) was not found prior to updating");
        //grab the status IDs for notifications
        var originalStatusId = existingJob.JobStatusId ?? 0;
        var newStatusId = job.JobStatusId ?? 0;
        // Save the original version for concurrency checking
        uint originalVersion = job.Version;

        // Update values while preserving change tracking for auditing
        context.Entry(existingJob).CurrentValues.SetValues(job);

        // Explicitly tell EF Core to use originalVersion as the concurrency token
        // This is the critical line that makes concurrency checking work
        context.Entry(existingJob).Property(j => j.Version).OriginalValue = originalVersion;

        await UpdateMaintenanceProblemTypes(selectedProblemTypes, job, context);
        await context.SaveChangesAsync(ct).ConfigureAwait(false);
        try
        {
            await notificationsService.SendMaintenanceJobUpdatedNotifications(id, originalStatusId, newStatusId);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "An error occurred sending maintenance update notifications for job {jobId}", id);
        }
        return existingJob;
    }

    public async Task<bool> DeleteMaintenanceJob(int id, CancellationToken ct = default)
    {
        await using var context = await contextFactory.CreateDbContextAsync(ct);
        var existing = await context.MaintenanceJobs
            .FindAsync([id], ct)
            .ConfigureAwait(false);

        if (existing == null)
        {
            return false;
        }

        context.MaintenanceJobs.Remove(existing);
        var changes = await context.SaveChangesAsync(ct).ConfigureAwait(false);

        return changes > 0;
    }

    public async Task<Comment> CreateMaintenanceComment(Comment comment, CancellationToken ct = default)
    {
        await using var context = await contextFactory.CreateDbContextAsync(ct);
        context.MaintenanceComments.Add(comment);
        await context.SaveChangesAsync(ct).ConfigureAwait(false);
        if (comment.IsPublic)
        {
            try
            {
                await notificationsService.SendMaintenanceCommentNotification(comment.JobId, comment.CommentText ?? string.Empty, ct);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "An error occurred sending comment notification for comment {commentId} on job {jobId}", comment.Id, comment.JobId);
            }
        }
        return comment;
    }

    public async Task<Job> AddMediaToJob(Job Job, List<Media> UploadedMedia, CancellationToken ct = default)
    {
        await using var context = await contextFactory.CreateDbContextAsync(ct);
        context.Attach(Job);
        foreach (Media media in UploadedMedia)
        {
            Job.JobMedia.Add(new JobMedia
            {
                JobId = Job.Id,
                Media = media,
            });
        }
        await context.SaveChangesAsync(ct).ConfigureAwait(false);
        return Job;

    }

    //TODO - There is some duplication between the two functions below
    public async Task<JobInfrastructure> AddInfrastructureToJob(JobInfrastructure jobInfrastructure, CancellationToken ct = default)
    {
        await using var context = await contextFactory.CreateDbContextAsync(ct);
        context.MaintenanceJobInfrastructure.Add(jobInfrastructure);
        await context.SaveChangesAsync(ct).ConfigureAwait(false);
        return jobInfrastructure;
    }
    public async Task<Job> AddInfrastructureToJob(Job job, InfrastructureItem infrastructureItem, CancellationToken ct = default)
    {
        await using var context = await contextFactory.CreateDbContextAsync(ct);
        context.Attach(job);
        var InfraJobToAdd = new JobInfrastructure() { InfrastructureId = infrastructureItem.Id, JobId = job.Id };
        job.JobInfrastructure.Add(InfraJobToAdd);

        await context.SaveChangesAsync(ct).ConfigureAwait(false);
        return job;
    }

    public async Task<bool> RemoveInfrastructureFromJob(int jobId, int infrastructureId, CancellationToken ct = default)
    {
        await using var context = await contextFactory.CreateDbContextAsync(ct);
        var existing = await context.MaintenanceJobInfrastructure
            .FirstOrDefaultAsync(ji => ji.JobId == jobId && ji.InfrastructureId == infrastructureId, ct)
            .ConfigureAwait(false) ?? throw new Exception($"Job-Infrastructure link being deleted (Job ID: {jobId}, Infrastructure ID: {infrastructureId}) was not found prior to deleting");
        context.MaintenanceJobInfrastructure.Remove(existing);
        var changes = await context.SaveChangesAsync(ct).ConfigureAwait(false);
        return changes > 0;
    }

    public async Task<bool> DeleteMaintenanceComment(int id, CancellationToken ct = default)
    {
        await using var context = await contextFactory.CreateDbContextAsync(ct);
        var existing = await context.MaintenanceComments
            .FindAsync([id], ct)
            .ConfigureAwait(false) ?? throw new Exception($"Maintenance comment being deleted (ID: {id}) was not found prior to deleting");
        context.MaintenanceComments.Remove(existing);
        var changes = await context.SaveChangesAsync(ct).ConfigureAwait(false);
        return changes > 0;
    }

    public async Task<Comment> UpdateMaintenanceComment(Comment comment, CancellationToken ct = default)
    {
        await using var context = await contextFactory.CreateDbContextAsync(ct);
        var existingComment = await context.MaintenanceComments.FindAsync([comment.Id], ct)
            ?? throw new Exception($"Maintenance comment being edited (ID: {comment.Id}) was not found prior to updating");
        context.Entry(existingComment).CurrentValues.SetValues(comment);
        await context.SaveChangesAsync(ct).ConfigureAwait(false);
        return existingComment;

    }

    public async Task<JobContact> AddContactToJob(Job job, Contact contact, CancellationToken ct = default)
    {
        await using var context = await contextFactory.CreateDbContextAsync(ct);
        context.Contacts.Add(contact);
        await context.SaveChangesAsync(ct).ConfigureAwait(false);
        JobContact jobContact = new() { ContactId = contact.Id, JobId = job.Id };
        context.MaintenanceJobContact.Add(jobContact);
        await context.SaveChangesAsync(ct).ConfigureAwait(false);
        return jobContact;
    }

    public async Task<Job> RemoveRedactionFromJob(int id, CancellationToken ct = default)
    {
        await using var context = await contextFactory.CreateDbContextAsync(ct);
        var existingJob = await context.MaintenanceJobs.Where(j => j.Id == id).SingleAsync(ct)
                           ?? throw new Exception($"Maintenance job being edited (ID: {id}) was not found prior to updating");

        existingJob.RedactedProblemDescription = null;
        await context.SaveChangesAsync(ct).ConfigureAwait(false);
        return existingJob;
    }
    public async Task<ProblemType[]> GetMaintenanceProblemTypes(CancellationToken ct = default)
    {
        //TODO - Cache
        await using var context = await contextFactory.CreateDbContextAsync(ct);
        return await context.ProblemTypes
            .AsNoTracking()
            .OrderBy(pt => pt.Name)
            .ToArrayAsync(ct)
            .ConfigureAwait(false);
    }

    public async Task<JobStatus[]> GetMaintenanceJobStatuses(CancellationToken ct = default)
    {
        //TODO - Cache
        await using var context = await contextFactory.CreateDbContextAsync(ct);
        return await context.MaintenanceJobStatuses
            .AsNoTracking()
            .OrderBy(s => s.SortOrder)
            .ToArrayAsync(ct)
            .ConfigureAwait(false);
    }

    public async Task<JobPriority[]> GetMaintenanceJobPriorities(CancellationToken ct = default)
    {
        //TODO - Cache
        await using var context = await contextFactory.CreateDbContextAsync(ct);
        return await context.MaintenanceJobPriorities
            .AsNoTracking()
            .OrderBy(s => s.SortOrder)
            .ToArrayAsync(ct)
            .ConfigureAwait(false);
    }

    public async Task<IReadOnlyCollection<Team>> GetMaintenanceTeams(CancellationToken ct = default)
    {
        //TODO - Cache
        await using var context = await contextFactory.CreateDbContextAsync(ct);
        return await context.MaintenanceTeams
            .AsNoTracking()
            .OrderBy(p => p.Name)
            .ToArrayAsync(ct)
            .ConfigureAwait(false);
    }

    private static async Task UpdateMaintenanceProblemTypes(IList<int> selectedProblemTypes, Job job, ApplicationDbContext context)
    {
        if (job is null) return;

        // Retrieve the existing problem types for the job
        var existingProblemTypes = await context.MaintenanceJobProblemTypes
            .Where(c => c.JobId == job.Id)
            .ToListAsync();

        // Determine the problem types to remove
        var problemTypesToRemove = existingProblemTypes
            .Where(c => !selectedProblemTypes.Contains(c.ProblemTypeId))
            .ToList();

        // Remove the entities
        context.MaintenanceJobProblemTypes.RemoveRange(problemTypesToRemove);

        // Determine the problem types to add
        var problemTypesToAdd = selectedProblemTypes
            .Where(problemTypeId => !existingProblemTypes.Exists(c => c.ProblemTypeId == problemTypeId))
            .Select(problemTypeId => new JobProblemType { ProblemTypeId = problemTypeId, JobId = job.Id })
            .ToList();

        // Add the new problem types
        context.MaintenanceJobProblemTypes.AddRange(problemTypesToAdd);

        // Mark entities as unchanged if they haven't actually changed
        foreach (var existingProblemType in existingProblemTypes.Where(existingProblemType => selectedProblemTypes.Contains(existingProblemType.ProblemTypeId)))
        {
            context.Entry(existingProblemType).State = EntityState.Unchanged;
        }
    }

    private static Instant ConvertDateToInstant(DateOnly date)
    {
        var timezone = DateTimeZoneProviders.Tzdb.GetSystemDefault();
        var localDate = LocalDate.FromDateOnly(date);
        var zonedDate = localDate.AtStartOfDayInZone(timezone);
        return zonedDate.ToInstant();
    }

    public async Task<bool> MaintenanceJobExists(int id, CancellationToken ct = default)
    {
        await using var context = await contextFactory.CreateDbContextAsync(ct);
        return await context.MaintenanceJobs
            .AnyAsync(j => j.Id == id, cancellationToken: ct)
            .ConfigureAwait(false);
    }

    #region Public Data Accessors

    public async Task<JobPublicViewModel?> GetPublicMaintenanceJobById(int id, CancellationToken ct = default)
    {
        var job = await GetMaintenanceJobById(id, ct).ConfigureAwait(false);
        if (job is null)
        {
            return null;
        }
        return job.ToPublicViewModel(csideOptions.Value.IDPrefixes.Maintenance);
    }

    public async Task<PagedResult<JobSimplePublicViewModel>> GetPublicMaintenanceJobsBySearchParameters(
        string? RouteId,
        string[]? ParishIds,
        string? ParishId,
        string? AssignedToTeamId,
        string? JobPriorityId,
        bool? IsComplete,
        string? JobStatusId,
        DateOnly? LogDateFrom,
        DateOnly? LogDateTo,
        DateOnly? CompletedDateFrom,
        DateOnly? CompletedDateTo,
        string OrderBy = "Id",
        ListSortDirection OrderDirection = ListSortDirection.Descending,
        int PageNumber = 1,
        int PageSize = IMaintenanceJobsService.DefaultPageSize,
        CancellationToken ct = default)
    {
        var take = PageSize < 1 ? IMaintenanceJobsService.DefaultPageSize : PageSize;
        var skip = PageNumber < 1 ? 0 : (PageNumber - 1) * take;
        await using var context = await contextFactory.CreateDbContextAsync(ct);

        var query = context.MaintenanceJobs
            .AsNoTracking()
            .IgnoreAutoIncludes()
            .AsQueryable();

        if (RouteId is not null)
        {
            query = query.Where(j => j.RouteId == RouteId.ToUpper());
        }

        query = ApplySearchFilters(query,
                                   ParishIds,
                                   ParishId,
                                   AssignedToTeamId,
                                   JobPriorityId,
                                   IsComplete,
                                   JobStatusId,
                                   [],
                                   LogDateFrom,
                                   LogDateTo,
                                   CompletedDateFrom,
                                   CompletedDateTo);

        var totalCount = await query.CountAsync(cancellationToken: ct);

        query = ApplyOrdering(query, OrderBy, OrderDirection);

        var maintIdPrefix = csideOptions.Value.IDPrefixes.Maintenance;

        var results = await query
            .Skip(skip)
            .Take(take)
            .Select(j => new JobSimplePublicViewModel
            {
                Id = j.Id,
                ReferenceNo = maintIdPrefix + j.Id,
                LogDate = j.LogDate != null ? new DateOnly(j.LogDate.Value.ToDateTimeUtc().Year, j.LogDate.Value.ToDateTimeUtc().Month, j.LogDate.Value.ToDateTimeUtc().Day) : null,
                CompletionDate = j.CompletionDate != null ? new DateOnly(j.CompletionDate.Value.Year, j.CompletionDate.Value.Month, j.CompletionDate.Value.Day) : null,
                Status = j.JobStatus != null ? j.JobStatus.Description : null,
                IsComplete = j.JobStatus != null && j.JobStatus.IsComplete,
                IsDuplicate = j.JobStatus != null && j.JobStatus.IsDuplicate,
                Priority = j.JobPriority != null ? j.JobPriority.Description : null,
                Route = j.RouteId,
                MaintenanceTeam = j.MaintenanceTeam != null ? j.MaintenanceTeam.Name : null,
                Parish = j.Parish != null ? j.Parish.Name : null
            })
            .ToListAsync(cancellationToken: ct);

        return new PagedResult<JobSimplePublicViewModel>
        {
            Results = results,
            TotalResults = totalCount,
            PageSize = take,
            PageNumber = PageNumber
        };

    }

    public async Task<JobPublicViewModel?> CreateMaintenanceJobFromPublic(JobPublicCreateModel model, CancellationToken ct = default)
    {
        try
        {
            // 1. Initialize and validate job
            var job = await InitializeJobFromModel(model, ct);

            var validator = new JobValidator(contextFactory, localizer, this, rightsOfWayService);
            var validationResult = await validator.ValidateAsync(job, ct);
            if (!validationResult.IsValid)
            {
                logger.LogWarning("Validation failed for public maintenance job creation: {ValidationErrors}",
                    string.Join(", ", validationResult.Errors.Select(e => e.ErrorMessage)));
                throw new ValidationException("Validation failed for maintenance job creation", validationResult.Errors);
            }

            // 2. Create the job
            var createdJob = await CreateMaintenanceJob(job, [], ct).ConfigureAwait(false);

            // 3. Handle contacts
            await ProcessContactDetails(createdJob, model, ct);

            // 4. Return result
            return createdJob.ToPublicViewModel(csideOptions.Value.IDPrefixes.Maintenance);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Exception occurred while creating public maintenance job");
            throw;
        }
    }

    private async Task<Job> InitializeJobFromModel(JobPublicCreateModel model, CancellationToken ct)
    {
        var reportedPoint = new Point(model.Easting, model.Northing) { SRID = 27700 };
        var nearestRoute = await rightsOfWayService.GetNearestRoute(reportedPoint, 50, ct);
        var jobStatuses = await GetMaintenanceJobStatuses(ct);
        var jobPriorities = await GetMaintenanceJobPriorities(ct);

        // Some clients send HTML-encoded text, so decode it here as a defensive measure.
        var decodedProblemDescription = WebUtility.HtmlDecode(model.ProblemDescription);

        return new Job
        {
            RouteId = nearestRoute?.RouteCode,
            ProblemDescription = decodedProblemDescription,
            LoggedByName = "Public",
            JobStatusId = jobStatuses?.FirstOrDefault()?.Id,
            JobPriorityId = jobPriorities?.FirstOrDefault()?.Id,
            Geom = reportedPoint
        };
    }

    private async Task ProcessContactDetails(Job createdJob, JobPublicCreateModel model, CancellationToken ct)
    {
        if (HasReporterContact(model))
        {
            await ProcessReporterContact(createdJob, model, ct);
        }

        if (HasLandownerContact(model))
        {
            await ProcessLandownerContact(createdJob, model, ct);
        }
    }

    private static bool HasReporterContact(JobPublicCreateModel model) =>
        !string.IsNullOrEmpty(model.ContactName) ||
        !string.IsNullOrEmpty(model.ContactEmail) ||
        !string.IsNullOrEmpty(model.ContactPrimaryNo) ||
        !string.IsNullOrEmpty(model.ContactSecondaryNo) ||
        !string.IsNullOrEmpty(model.ContactOrganisationName);

    private static bool HasLandownerContact(JobPublicCreateModel model) =>
        !string.IsNullOrEmpty(model.LandownerName) ||
        !string.IsNullOrEmpty(model.LandownerEmail) ||
        !string.IsNullOrEmpty(model.LandownerPrimaryNo) ||
        !string.IsNullOrEmpty(model.LandownerSecondaryNo) ||
        !string.IsNullOrEmpty(model.LandownerOrganisationName);

    private async Task ProcessReporterContact(Job createdJob, JobPublicCreateModel model, CancellationToken ct)
    {
        var contactTypeId = await GetContactTypeId("Reporter", ct);
        if (contactTypeId is null)
        {
            logger.LogWarning("Reporter Contact Type could not be found in Contact Types table. Reporter details not recorded for {maintJobId}", createdJob.Id);
            return;
        }

        var reporter = CreateContact(model.ContactName, model.ContactEmail,
            model.ContactPrimaryNo, model.ContactSecondaryNo,
            model.ContactOrganisationName, contactTypeId);

        await AddContactToJob(createdJob, reporter, ct).ConfigureAwait(false);

        if (!string.IsNullOrEmpty(model.ContactEmail))
        {
            await HandleReporterEmailNotifications(model, createdJob, ct);
        }
    }

    private async Task ProcessLandownerContact(Job createdJob, JobPublicCreateModel model, CancellationToken ct)
    {
        var contactTypeId = await GetContactTypeId("Landowner", ct);
        if (contactTypeId is null)
        {
            logger.LogWarning("Landowner Contact Type could not be found in Contact Types table. Landowner details not recorded for {maintJobId}", createdJob.Id);
            return;
        }

        var landowner = CreateContact(model.LandownerName, model.LandownerEmail,
            model.LandownerPrimaryNo, model.LandownerSecondaryNo,
            model.LandownerOrganisationName, contactTypeId);

        await AddContactToJob(createdJob, landowner, ct).ConfigureAwait(false);
    }

    private async Task<int?> GetContactTypeId(string contactTypeName, CancellationToken ct)
    {
        var contactTypes = await sharedDataService.GetContactTypeOptions(ct);
        return contactTypes.FirstOrDefault(ct => ct.Name.Equals(contactTypeName, StringComparison.OrdinalIgnoreCase))?.Id;
    }

    private static Contact CreateContact(string? name, string? email, string? primaryNo,
        string? secondaryNo, string? orgName, int? contactTypeId)
    {
        return new Contact
        {
            Name = name,
            Email = email,
            PrimaryContactNo = primaryNo,
            SecondaryContactNo = secondaryNo,
            OrganisationName = orgName,
            ContactTypeId = contactTypeId
        };
    }

    private async Task HandleReporterEmailNotifications(JobPublicCreateModel model, Job createdJob, CancellationToken ct)
    {
        try
        {
            // Send notification email
            var emailSent = await emailSender.SendMaintenanceJobLoggedNotificationEmail(
                model.ContactEmail!, createdJob.Id, model.ReceiveUpdates);

            if (!emailSent)
            {
                logger.LogWarning("Failed to send maintenance job logged notification email to {email} for maintenance job {maintJobId}",
                    model.ContactEmail, createdJob.Id);
            }

            // Handle subscription signup
            if (model.ReceiveUpdates)
            {
                var signUpSuccess = await SignUpUserToMaintenanceJobUpdates(
                    createdJob.Id, model.ContactEmail!, false, ct).ConfigureAwait(false);

                if (!signUpSuccess)
                {
                    logger.LogWarning("Failed to sign up {email} to updates for maintenance job {maintJobId}",
                        model.ContactEmail, createdJob.Id);
                }
            }
        }catch(Exception ex)
        {
            logger.LogError(ex, "An error occurred processing the email notificatons for a new job");
        }
    }

    public async Task<bool> SignUpUserToMaintenanceJobUpdates(int jobId, string email, bool withNotification = false, CancellationToken ct = default)
    {
        await using var context = await contextFactory.CreateDbContextAsync(ct);
        try
        {
            // Normalize email address for consistent storage and lookup
            var normalizedEmail = email.Trim().ToLowerInvariant();

            // Check if user is already subscribed
            var existingSubscription = await context.MaintenanceJobSubscribers
                .FirstOrDefaultAsync(s => s.JobId == jobId && s.EmailAddress == normalizedEmail, ct)
                .ConfigureAwait(false);

            if (existingSubscription is not null)
            {
                // User is already subscribed, return success
                logger.LogInformation("User is already subscribed to maintenance job {jobId}", jobId);
                return true;
            }

            var sub = new JobSubscriber
            {
                JobId = jobId,
                EmailAddress = normalizedEmail
            };
            context.MaintenanceJobSubscribers.Add(sub);
            await context.SaveChangesAsync(ct).ConfigureAwait(false);
            
            if (withNotification)
            {
                await emailSender.SendMaintenanceJobSignUpConfirmationEmail(normalizedEmail, jobId, sub.UnsubscribeToken);
            }

            return true;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "There was an error signing up a user to maintenance job {jobId} update emails", jobId);
            return false;
        }
    }

    public async Task<bool> UnsubscribeFromNotifications(Guid unsubscribeToken, CancellationToken ct = default)
    {
        await using var context = await contextFactory.CreateDbContextAsync(ct);
        try
        {
            await context.MaintenanceJobSubscribers.Where(js => js.UnsubscribeToken == unsubscribeToken)
                .ExecuteDeleteAsync(ct)
                .ConfigureAwait(false);

            return true;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "There was an error unsubscribing a user using unsubscribe token {token}", unsubscribeToken);
            return false;
        }
    }
    #endregion

}