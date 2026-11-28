using CordBackend.Data;
using CordBackend.DTOs;
using CordBackend.Models;
using CordBackend.Storage;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Route = CordBackend.Models.Route;

namespace CordBackend.Controllers;

[ApiController]
[Route("api/coordinates")]
[Authorize]
public sealed class CoordinateController(
    CordDbContext dbContext,
    IImageStorageClient imageStorageClient,
    ILogger<CoordinateController> logger) : ControllerBase
{
    [HttpGet]
    [ProducesResponseType<CoordinateExportDTO>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<CoordinateExportDTO>> GetCoordinates(
        CancellationToken cancellationToken)
    {
        var user = await GetAuthenticatedUserAsync(cancellationToken);
        if (user is null)
        {
            return User.FindFirst("sub")?.Value is null
                ? Unauthorized(new ProblemDetails
                {
                    Status = StatusCodes.Status401Unauthorized,
                    Title = "Google subject claim is missing."
                })
                : NotFound(new ProblemDetails
                {
                    Status = StatusCodes.Status404NotFound,
                    Title = "User has not been registered."
                });
        }
        return Ok(await GetCoordinateExportAsync(user, cancellationToken));
    }

    [HttpPost]
    [ProducesResponseType<CreateCoordinatesResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<CreateCoordinatesResponse>> CreateCoordinates(
        [FromBody] CoordinateExportDTO export,
        CancellationToken cancellationToken)
    {
        var user = await GetAuthenticatedUserAsync(cancellationToken);
        if (user is null)
        {
            return User.FindFirst("sub")?.Value is null
                ? Unauthorized(new ProblemDetails
                {
                    Status = StatusCodes.Status401Unauthorized,
                    Title = "Google subject claim is missing."
                })
                : NotFound(new ProblemDetails
                {
                    Status = StatusCodes.Status404NotFound,
                    Title = "User has not been registered."
                });
        }

        // The client sends its full local state, so this endpoint treats the payload as
        // the desired set: anything missing from it is deleted for this user.
        var incomingCoordinates = DeduplicateCoordinates(export.Coordinates);
        var incomingRoutes = DeduplicateRoutes(export.Routes);

        var existingRoutes = await dbContext.Routes
            .Include(route => route.Coordinates)
            .Where(route => route.UserId == user.Id)
            .ToListAsync(cancellationToken);

        var existingCoordinates = await dbContext.Coordinates
            .Where(coordinate => coordinate.UserId == user.Id)
            .ToListAsync(cancellationToken);

        var imageIdsToDelete = new List<string>();
        var imageIdsToUpload = new List<string>();

        ReconcileStandaloneCoordinates(
            incomingCoordinates,
            existingCoordinates,
            user,
            imageIdsToDelete,
            imageIdsToUpload);

        ReconcileRoutes(
            incomingRoutes,
            existingRoutes,
            user,
            imageIdsToDelete,
            imageIdsToUpload);

        logger.LogInformation(
            "Syncing {CoordinateCount} standalone coordinates and {RouteCount} routes for user {UserId}; "
            + "{DeleteCount} images will be removed and {UploadCount} uploads will be issued.",
            incomingCoordinates.Count,
            incomingRoutes.Count,
            user.Id,
            imageIdsToDelete.Distinct(StringComparer.Ordinal).Count(),
            imageIdsToUpload.Distinct(StringComparer.Ordinal).Count());

        await dbContext.SaveChangesAsync(cancellationToken);

        await DeleteImagesBestEffortAsync(user, imageIdsToDelete, cancellationToken);

        var distinctUploadIds = imageIdsToUpload
            .Distinct(StringComparer.Ordinal)
            .ToList();
        IReadOnlyList<PresignedImageUpload> imageUploads = distinctUploadIds.Count == 0
            ? []
            : await imageStorageClient.CreatePresignedPutUrlsAsync(
                user.GoogleSubject,
                distinctUploadIds,
                cancellationToken);

        var savedCoordinates = await GetCoordinateExportAsync(user, cancellationToken);
        return Ok(new CreateCoordinatesResponse
        {
            Coordinates = savedCoordinates.Coordinates,
            Routes = savedCoordinates.Routes,
            ImageUploads = imageUploads
                .Select(upload => new ImageUploadDTO
                {
                    ImageId = upload.ImageId,
                    Url = upload.Url,
                    ExpiresAtUtc = upload.ExpiresAtUtc
                })
                .ToList()
        });
    }

    [HttpPost("images/uploaded")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> MarkImagesAsUploaded(
        [FromBody] MarkImagesUploadedRequest request,
        CancellationToken cancellationToken)
    {
        var user = await GetAuthenticatedUserAsync(cancellationToken);
        if (user is null)
        {
            return User.FindFirst("sub")?.Value is null
                ? Unauthorized(new ProblemDetails
                {
                    Status = StatusCodes.Status401Unauthorized,
                    Title = "Google subject claim is missing."
                })
                : NotFound(new ProblemDetails
                {
                    Status = StatusCodes.Status404NotFound,
                    Title = "User has not been registered."
                });
        }

        var imageIds = request.ImageIds
            .Where(imageId => !string.IsNullOrWhiteSpace(imageId))
            .Distinct(StringComparer.Ordinal)
            .ToList();

        if (imageIds.Count == 0)
        {
            return Ok();
        }

        var coordinatesToUpdate = await dbContext.Coordinates
            .Where(coordinate => coordinate.UserId == user.Id
                && coordinate.ImageId != null
                && imageIds.Contains(coordinate.ImageId))
            .ToListAsync(cancellationToken);

        foreach (var coordinate in coordinatesToUpdate)
        {
            coordinate.UploadedSuccessfully = true;
        }

        await dbContext.SaveChangesAsync(cancellationToken);
        return Ok();
    }

    [HttpDelete]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> DeleteCoordinates(CancellationToken cancellationToken)
    {
        var user = await GetAuthenticatedUserAsync(cancellationToken);
        if (user is null)
        {
            return User.FindFirst("sub")?.Value is null
                ? Unauthorized(new ProblemDetails
                {
                    Status = StatusCodes.Status401Unauthorized,
                    Title = "Google subject claim is missing."
                })
                : NotFound(new ProblemDetails
                {
                    Status = StatusCodes.Status404NotFound,
                    Title = "User has not been registered."
                });
        }

        var coordinates = await dbContext.Coordinates
            .Where(coordinate => coordinate.UserId == user.Id)
            .ToListAsync(cancellationToken);
        var routes = await dbContext.Routes
            .Where(route => route.UserId == user.Id)
            .ToListAsync(cancellationToken);

        var imageIds = coordinates
            .SelectMany(GetImageIds)
            .ToList();

        dbContext.Coordinates.RemoveRange(coordinates);
        dbContext.Routes.RemoveRange(routes);
        await dbContext.SaveChangesAsync(cancellationToken);

        await DeleteImagesBestEffortAsync(user, imageIds, cancellationToken);

        return Ok();
    }

    private void ReconcileStandaloneCoordinates(
        IReadOnlyList<CoordinateDTO> incoming,
        IReadOnlyList<Coordinate> existingCoordinates,
        User user,
        List<string> imageIdsToDelete,
        List<string> imageIdsToUpload)
    {
        var existing = existingCoordinates
            .Where(coordinate => coordinate.RouteId == null)
            .ToList();
        var existingByKey = existing
            .GroupBy(ToCoordinateKey)
            .ToDictionary(group => group.Key, group => group.First());
        var matched = new HashSet<Coordinate>();

        foreach (var dto in incoming)
        {
            if (existingByKey.TryGetValue(ToCoordinateKey(dto), out var coordinate))
            {
                matched.Add(coordinate);
                ApplyImageState(coordinate, dto, user.GoogleSubject, imageIdsToDelete, imageIdsToUpload);
                continue;
            }

            dbContext.Coordinates.Add(
                CreateCoordinate(dto, user.Id, user.GoogleSubject, imageIdsToUpload));
        }

        foreach (var coordinate in existing)
        {
            if (matched.Contains(coordinate))
            {
                continue;
            }

            imageIdsToDelete.AddRange(GetImageIds(coordinate));
            dbContext.Coordinates.Remove(coordinate);
        }
    }

    private void ReconcileRoutes(
        IReadOnlyList<RouteDTO> incoming,
        IReadOnlyList<Route> existingRoutes,
        User user,
        List<string> imageIdsToDelete,
        List<string> imageIdsToUpload)
    {
        var existingByKey = existingRoutes
            .GroupBy(ToRouteKey)
            .ToDictionary(group => group.Key, group => group.First());
        var matched = new HashSet<Route>();

        foreach (var routeDto in incoming)
        {
            if (!existingByKey.TryGetValue(ToRouteKey(routeDto), out var route))
            {
                route = new Route
                {
                    UserId = user.Id,
                    Name = routeDto.Name,
                    Date = routeDto.Date
                };
                dbContext.Routes.Add(route);

                foreach (var coordinateDto in DeduplicateCoordinates(routeDto.Coordinates))
                {
                    route.Coordinates.Add(CreateCoordinate(
                        coordinateDto,
                        user.Id,
                        user.GoogleSubject,
                        imageIdsToUpload,
                        route));
                }

                continue;
            }

            matched.Add(route);
            ReconcileRouteCoordinates(
                route,
                DeduplicateCoordinates(routeDto.Coordinates),
                user,
                imageIdsToDelete,
                imageIdsToUpload);
        }

        foreach (var route in existingRoutes)
        {
            if (matched.Contains(route))
            {
                continue;
            }

            foreach (var coordinate in route.Coordinates.ToList())
            {
                imageIdsToDelete.AddRange(GetImageIds(coordinate));
                dbContext.Coordinates.Remove(coordinate);
            }

            dbContext.Routes.Remove(route);
        }
    }

    private void ReconcileRouteCoordinates(
        Route route,
        IReadOnlyList<CoordinateDTO> incoming,
        User user,
        List<string> imageIdsToDelete,
        List<string> imageIdsToUpload)
    {
        var existing = route.Coordinates.ToList();
        var existingByKey = existing
            .GroupBy(ToCoordinateKey)
            .ToDictionary(group => group.Key, group => group.First());
        var matched = new HashSet<Coordinate>();

        foreach (var dto in incoming)
        {
            if (existingByKey.TryGetValue(ToCoordinateKey(dto), out var coordinate))
            {
                matched.Add(coordinate);
                ApplyImageState(coordinate, dto, user.GoogleSubject, imageIdsToDelete, imageIdsToUpload);
                continue;
            }

            route.Coordinates.Add(CreateCoordinate(
                dto,
                user.Id,
                user.GoogleSubject,
                imageIdsToUpload,
                route));
        }

        foreach (var coordinate in existing)
        {
            if (matched.Contains(coordinate))
            {
                continue;
            }

            imageIdsToDelete.AddRange(GetImageIds(coordinate));
            route.Coordinates.Remove(coordinate);
            dbContext.Coordinates.Remove(coordinate);
        }
    }

    private void ApplyImageState(
        Coordinate coordinate,
        CoordinateDTO dto,
        string googleSubject,
        List<string> imageIdsToDelete,
        List<string> imageIdsToUpload)
    {
        if (!dto.HasImage)
        {
            if (!string.IsNullOrWhiteSpace(coordinate.ImageId))
            {
                imageIdsToDelete.Add(coordinate.ImageId);
            }

            coordinate.HasImage = false;
            coordinate.UploadedSuccessfully = false;
            coordinate.ImageId = null;
            coordinate.ImageUrl = null;
            return;
        }

        coordinate.HasImage = true;

        if (string.IsNullOrWhiteSpace(coordinate.ImageId))
        {
            coordinate.ImageId = Guid.NewGuid().ToString("N");
            coordinate.UploadedSuccessfully = false;
        }

        if (string.IsNullOrWhiteSpace(coordinate.ImageUrl))
        {
            coordinate.ImageUrl = imageStorageClient.GetImageUrl(
                googleSubject,
                coordinate.ImageId);
        }

        if (!coordinate.UploadedSuccessfully)
        {
            imageIdsToUpload.Add(coordinate.ImageId);
        }
    }

    private async Task DeleteImagesBestEffortAsync(
        User user,
        IReadOnlyCollection<string> imageIds,
        CancellationToken cancellationToken)
    {
        var distinctImageIds = imageIds
            .Where(imageId => !string.IsNullOrWhiteSpace(imageId))
            .Distinct(StringComparer.Ordinal)
            .ToList();

        if (distinctImageIds.Count == 0)
        {
            return;
        }

        try
        {
            await imageStorageClient.DeleteImagesAsync(
                user.GoogleSubject,
                distinctImageIds,
                cancellationToken);
            logger.LogInformation(
                "Deleted {ImageCount} image(s) from S3 for user {UserId}.",
                distinctImageIds.Count,
                user.Id);
        }
        catch (Exception exception)
        {
            // The database is already consistent; surface the failure without failing the sync.
            logger.LogError(
                exception,
                "Failed to delete {ImageCount} image(s) from S3 for user {UserId}.",
                distinctImageIds.Count,
                user.Id);
        }
    }

    private Task<User?> GetAuthenticatedUserAsync(CancellationToken cancellationToken)
    {
        var googleSubject = User.FindFirst("sub")?.Value;
        if (string.IsNullOrWhiteSpace(googleSubject))
        {
            return Task.FromResult<User?>(null);
        }

        return dbContext.Users.SingleOrDefaultAsync(
            user => user.GoogleSubject == googleSubject,
            cancellationToken);
    }

    private Coordinate CreateCoordinate(
        CoordinateDTO dto,
        int userId,
        string googleSubject,
        List<string> imageIdsToUpload,
        Route? route = null)
    {
        var coordinate = new Coordinate
        {
            UserId = userId,
            Latitude = dto.Latitude,
            Longitude = dto.Longitude,
            Date = dto.Date ?? string.Empty,
            Route = route
        };

        if (dto.HasImage)
        {
            coordinate.HasImage = true;
            coordinate.ImageId = Guid.NewGuid().ToString("N");
            coordinate.ImageUrl = imageStorageClient.GetImageUrl(
                googleSubject,
                coordinate.ImageId);
            imageIdsToUpload.Add(coordinate.ImageId);
        }

        return coordinate;
    }

    private static IReadOnlyList<CoordinateDTO> DeduplicateCoordinates(
        IEnumerable<CoordinateDTO> coordinates) =>
        coordinates
            .GroupBy(ToCoordinateKey)
            .Select(group => group.OrderByDescending(dto => dto.HasImage).First())
            .ToList();

    private static IReadOnlyList<RouteDTO> DeduplicateRoutes(IEnumerable<RouteDTO> routes) =>
        routes
            .GroupBy(ToRouteKey)
            .Select(group => new RouteDTO
            {
                Name = group.Key.Name,
                Date = group.Key.Date,
                Coordinates = DeduplicateCoordinates(
                    group.SelectMany(route => route.Coordinates)).ToList()
            })
            .ToList();

    private static IEnumerable<string> GetImageIds(Coordinate coordinate)
    {
        if (!string.IsNullOrWhiteSpace(coordinate.ImageId))
        {
            yield return coordinate.ImageId;
        }
    }

    private static CoordinateKey ToCoordinateKey(CoordinateDTO dto) =>
        new(dto.Latitude, dto.Longitude, dto.Date ?? string.Empty);

    private static CoordinateKey ToCoordinateKey(Coordinate coordinate) =>
        new(coordinate.Latitude, coordinate.Longitude, coordinate.Date);

    private static RouteKey ToRouteKey(RouteDTO dto) =>
        new(dto.Name ?? string.Empty, dto.Date ?? string.Empty);

    private static RouteKey ToRouteKey(Route route) =>
        new(route.Name, route.Date);

    private async Task<CoordinateExportDTO> GetCoordinateExportAsync(
        User user,
        CancellationToken cancellationToken)
    {
        var coordinatesMissingImageUrl = await dbContext.Coordinates
            .Where(coordinate => coordinate.UserId == user.Id
                && coordinate.HasImage
                && coordinate.ImageId != null
                && coordinate.ImageId != string.Empty
                && (coordinate.ImageUrl == null || coordinate.ImageUrl == string.Empty))
            .ToListAsync(cancellationToken);

        foreach (var coordinate in coordinatesMissingImageUrl)
        {
            coordinate.ImageUrl = imageStorageClient.GetImageUrl(
                user.GoogleSubject,
                coordinate.ImageId!);
        }

        if (coordinatesMissingImageUrl.Count > 0)
        {
            await dbContext.SaveChangesAsync(cancellationToken);
            logger.LogInformation(
                "Backfilled and saved image URLs for {ImageCount} existing coordinates.",
                coordinatesMissingImageUrl.Count);
        }

        var standaloneCoordinates = await dbContext.Coordinates
            .AsNoTracking()
            .Where(coordinate => coordinate.UserId == user.Id && coordinate.RouteId == null)
            .Select(coordinate => new CoordinateDTO
            {
                Latitude = coordinate.Latitude,
                Longitude = coordinate.Longitude,
                Date = coordinate.Date,
                HasImage = coordinate.HasImage,
                ImageId = coordinate.ImageId,
                ImageUrl = coordinate.ImageUrl,
                UploadedSuccessfully = coordinate.UploadedSuccessfully
            })
            .ToListAsync(cancellationToken);

        var routes = await dbContext.Routes
            .AsNoTracking()
            .Where(route => route.UserId == user.Id)
            .Select(route => new RouteDTO
            {
                Name = route.Name,
                Date = route.Date,
                Coordinates = route.Coordinates
                    .OrderBy(coordinate => coordinate.Id)
                    .Select(coordinate => new CoordinateDTO
                    {
                        Latitude = coordinate.Latitude,
                        Longitude = coordinate.Longitude,
                        Date = coordinate.Date,
                        HasImage = coordinate.HasImage,
                        ImageId = coordinate.ImageId,
                        ImageUrl = coordinate.ImageUrl,
                        UploadedSuccessfully = coordinate.UploadedSuccessfully
                    })
                    .ToList()
            })
            .ToListAsync(cancellationToken);

        var loadedCoordinates = standaloneCoordinates
            .Concat(routes.SelectMany(route => route.Coordinates))
            .ToList();
        logger.LogInformation(
            "Loaded {CoordinateCount} standalone coordinates and {RouteCount} routes; "
            + "{ImageCount} coordinates have persisted image URLs.",
            standaloneCoordinates.Count,
            routes.Count,
            loadedCoordinates.Count(coordinate => !string.IsNullOrWhiteSpace(coordinate.ImageUrl)));

        return new CoordinateExportDTO
        {
            Coordinates = standaloneCoordinates,
            Routes = routes
        };
    }

    private readonly record struct CoordinateKey(double Latitude, double Longitude, string Date);

    private readonly record struct RouteKey(string Name, string Date);
}
