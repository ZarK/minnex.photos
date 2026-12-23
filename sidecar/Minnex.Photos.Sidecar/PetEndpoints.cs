using System.Text.Json.Nodes;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// The pets routes: <c>pets.list</c> and <c>pets.get</c>. A pet's photos are read through the Library with the pet's value
/// of the Pets filter; its page, faces and naming are read through the people routes, as a person's are.
/// </summary>
public static class PetEndpoints
{
  private static readonly string[] ReadMethods = { HttpMethods.Get, HttpMethods.Head };

  public static IEndpointRouteBuilder MapPetEndpoints(this IEndpointRouteBuilder app)
  {
    app.MapMethods("/api/app/pets", ReadMethods, (HttpContext context, PetQueries queries) => Json(context, queries.List()));

    app.MapMethods("/api/app/pets/{petId}", ReadMethods, (HttpContext context, PetQueries queries, string petId) =>
        queries.Get(petId) is { } pet ? Json(context, pet) : NotFound(context, petId));

    return app;
  }

  private static IResult Json(HttpContext context, JsonObject body)
  {
    body["traceId"] = SidecarApi.ReadTraceId(context);
    body["spanId"] = SidecarApi.ReadSpanId(context);
    return Results.Text(body.ToJsonString(), "application/json");
  }

  private static IResult NotFound(HttpContext context, string petId) =>
      SidecarApi.ErrorResult(context, StatusCodes.Status404NotFound, "pet_not_found", $"No pet '{petId}' exists.");
}
