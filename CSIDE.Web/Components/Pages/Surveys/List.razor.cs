using BlazorBootstrap;
using CSIDE.Data.Models.Surveys;
using CSIDE.Data.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using System.ComponentModel;
using System.Data.Common;
using System.Security.Claims;

namespace CSIDE.Web.Components.Pages.Surveys
{
    public partial class List(IInfrastructureService infrastructureService,
                              IMaintenanceJobsService maintenanceJobsService,
                              ILogger<List> logger,
                              NavigationManager navigationManager)
    {
        private List<BreadcrumbItem>? NavItems;
        public string? ErrorMessage { get; set; }
        public bool IsBusy { get; set; }
        [CascadingParameter]
        private Task<AuthenticationState>? AuthenticationState { get; set; }
        private bool CanViewAllSurveys { get; set; }
        private string? SurveyorId { get; set; }
        private int[] UserMaintenanceTeamIds { get; set; } = [];
        private bool FilterByMyArea { get; set; } = true;
        private Grid<BridgeSurveyListViewModel>? SurveysAwaitingValidationGrid { get; set; }
        protected override async Task OnInitializedAsync()
        {
            IsBusy = true;
            NavItems =
            [
                new BreadcrumbItem{ Text = localizer["Home Title"], Href = "" },
                new BreadcrumbItem{ Text = localizer["Surveys Title"], Href="surveys" },
                new BreadcrumbItem{ Text = localizer["Existing Bridge Surveys Title"], IsCurrentPage = true },
            ];
            try
            {
                if (AuthenticationState is null)
                {
                    return;
                }

                var user = (await AuthenticationState).User;
                if (user.IsInRole("Survey Validator") || user.IsInRole("Administrator"))
                {
                    if (user.UserId is { } userId)
                    {
                        UserMaintenanceTeamIds = [.. await maintenanceJobsService.GetMaintenanceTeamIdsForUser(userId)];
                    }

                    CanViewAllSurveys = true;
                }
                else if (user.IsInRole("Ranger") || user.IsInRole("Surveyor"))
                {
                    SurveyorId = user.UserId;
                }
            }
            catch (DbException ex)
            {
                logger.LogError(ex, "An error occurred getting maintenance teams for the survey list");
                ErrorMessage = localizer["General Error Message"];
            }
            finally
            {
                IsBusy = false;
            }
        }

        private async Task OnFilterByMyAreaChanged(ChangeEventArgs e)
        {
            FilterByMyArea = e.Value is true;
            if (SurveysAwaitingValidationGrid is not null)
            {
                await SurveysAwaitingValidationGrid.ResetPageNumber();
            }
        }

        private Task<GridDataProviderResult<BridgeSurveyListViewModel>> SurveysAwaitingValidationDataProvider(GridDataProviderRequest<BridgeSurveyListViewModel> request) =>
            LoadSurveyPage(request, [SurveyStatus.Completed], FilterByMyArea ? UserMaintenanceTeamIds : [], validationOnly: true);

        private Task<GridDataProviderResult<BridgeSurveyListViewModel>> IncompleteSurveysDataProvider(GridDataProviderRequest<BridgeSurveyListViewModel> request) =>
            LoadSurveyPage(request, [SurveyStatus.Incomplete], []);

        private Task<GridDataProviderResult<BridgeSurveyListViewModel>> FinishedSurveysDataProvider(GridDataProviderRequest<BridgeSurveyListViewModel> request) =>
            LoadSurveyPage(request, [SurveyStatus.Rejected, SurveyStatus.Verified], []);

        private async Task<GridDataProviderResult<BridgeSurveyListViewModel>> LoadSurveyPage(
            GridDataProviderRequest<BridgeSurveyListViewModel> request, SurveyStatus[] statuses,
            int[] maintenanceTeamIds, bool validationOnly = false)
        {
            if (!CanViewAllSurveys && (validationOnly || SurveyorId is null))
            {
                return new() { Data = [], TotalCount = 0 };
            }

            var sort = request.Sorting?.FirstOrDefault();
            var sortDirection = sort?.SortDirection == SortDirection.Descending
                ? ListSortDirection.Descending : ListSortDirection.Ascending;

            try
            {
                var result = await infrastructureService.GetBridgeSurveysPage(
                    statuses, SurveyorId, maintenanceTeamIds, sort?.SortString, sortDirection,
                    request.PageNumber, request.PageSize, request.CancellationToken);

                return new() { Data = result.Results, TotalCount = result.TotalResults, PageNumber = result.PageNumber };
            }
            catch (DbException ex)
            {
                logger.LogError(ex, "An error occurred getting survey list page {PageNumber}", request.PageNumber);
                ErrorMessage = localizer["General Error Message"];
                await InvokeAsync(StateHasChanged);
                return new() { Data = [], TotalCount = 0, PageNumber = 1 };
            }
        }

        private void OnRowClick(GridRowEventArgs<BridgeSurveyListViewModel> args) => navigationManager.NavigateTo($"surveys/bridge/{args.Item.Id}/details");
    }
}