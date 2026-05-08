using JasperFx;
using Marten;
using Wolverine;
using Wolverine.Http;
using Wolverine.Marten;

var builder = WebApplication.CreateBuilder(args);

//var conn = Environment.GetEnvironmentVariable("REPRO_PG")
//           ?? "Host=localhost;Port=54399;Database=reprouow;Username=postgres;Password=postgres";

builder.Services
       .AddMarten(opts =>
       {
           opts.Connection("Host=localhost");
           opts.AutoCreateSchemaObjects = AutoCreate.All;
       })
       .IntegrateWithWolverine();

// Plain AddScoped<I,T> — no lambda factory in this registration.
builder.Services.AddScoped<IWidgetService, WidgetService>();

// THE TRIGGER. A service registered with a lambda factory. This is the only
// thing in the whole repro that's "opaque" to JasperFx codegen. Used as a
// ctor dep of a middleware below, applied conditionally per route.
//
// Same shape as helios's ISessionService registration.
builder.Services.AddScoped<IGlobalUserContext>(sp => new GlobalUserContext());

builder.Services.AddWolverineHttp();

builder.Host.UseWolverine(opts =>
{
    opts.Policies.AutoApplyTransactions();
});

var app = builder.Build();

app.MapWolverineEndpoints(opts =>
{
    // Path-filtered middleware. Endpoints under `/with-middleware/...` get the
    // middleware in their generated handler; endpoints under `/no-middleware/...`
    // do not. Same Marten config, same DI graph, same service — only the
    // presence of this middleware in the chain differs.
    opts.AddMiddleware<EmptyMiddleware>(
            chain => chain.RoutePattern!.RawText!.Contains("/with-middleware/", StringComparison.Ordinal));
});

return await app.RunJasperFxCommands(args);


// ---------- Domain ----------

public sealed record WidgetCreated(Guid WidgetId, string Name);

public sealed class Widget
{
    public Guid   Id   { get; set; }
    public string Name { get; set; } = "";

    public void Apply(WidgetCreated e)
    {
        Id   = e.WidgetId;
        Name = e.Name;
    }
}


// ---------- Service that ctor-injects IDocumentSession ----------

public interface IWidgetService
{
    Guid CreateViaService(string name);
}

public sealed class WidgetService(IDocumentSession session) : IWidgetService
{
    public Guid CreateViaService(string name)
    {
        var id  = Guid.NewGuid();
        var evt = new WidgetCreated(id, name);
        session.Events.StartStream<Widget>(id, evt);
        // No SaveChangesAsync — relying on Wolverine AutoApplyTransactions.
        return id;
    }
}


// ---------- Middleware whose only job is to be a lambda-factory-tainted ctor ----------

public interface IGlobalUserContext { }

public sealed class GlobalUserContext : IGlobalUserContext { }

// The middleware doesn't have to do anything. Its mere presence in the chain
// forces Wolverine codegen to construct it, which forces JasperFx to look at
// its ctor deps. IGlobalUserContext is a lambda-factory registration → its
// ServicePlan is ServiceLocationPlan with requiresServiceProvider=true. That
// flag propagates: ServiceCollectionServerVariableSource.ReplaceVariables
// then routes ALL standins on the method through GetRequiredService, which
// is what kills the inline ctor of WidgetService.
public sealed class EmptyMiddleware(IGlobalUserContext ctx)
{
    public void Before() => _ = ctx;
}


// ---------- Endpoints ----------

public sealed record CreateWidgetRequest(string Name);

public static class WidgetEndpoints
{
    // -------- no-middleware variants: events persist --------

    [WolverinePost("/widgets/no-middleware/via-service")]
    public static IResult NoMw_ViaService(CreateWidgetRequest req, IWidgetService svc)
    {
        svc.CreateViaService(req.Name);
        return Results.Ok();
    }

    [WolverinePost("/widgets/no-middleware/via-service-and-session")]
    public static IResult NoMw_ViaServiceAndSession(CreateWidgetRequest      req,
                                                    IWidgetService           svc,
                                                    IDocumentSession         session)
    {
        svc.CreateViaService(req.Name);
        return Results.Ok();
    }

    // -------- with-middleware variants: events lost --------

    [WolverinePost("/widgets/with-middleware/via-service")]
    public static IResult WithMw_ViaService(CreateWidgetRequest req, IWidgetService svc)
    {
        svc.CreateViaService(req.Name);
        return Results.Ok();
    }

    [WolverinePost("/widgets/with-middleware/via-service-and-session")]
    public static IResult WithMw_ViaServiceAndSession(CreateWidgetRequest    req,
                                                      IWidgetService         svc,
                                                      IDocumentSession       session)
    {
        // Even though `session` is in the signature, `svc` is service-located
        // due to the middleware cascade and gets a *different* session built
        // by DI. svc's writes go nowhere; session here is empty.
        svc.CreateViaService(req.Name);
        return Results.Ok();
    }

    // -------- control: writes via the endpoint's session parameter directly --------

    [WolverinePost("/widgets/with-middleware/direct-session")]
    public static IResult WithMw_DirectSession(CreateWidgetRequest req, IDocumentSession session)
    {
        var id  = Guid.NewGuid();
        session.Events.StartStream<Widget>(id, new WidgetCreated(id, req.Name));
        return Results.Ok();
    }

    [WolverineGet("/widgets/event-count")]
    public static async Task<IResult> EventCount(IQuerySession query, CancellationToken ct)
    {
        var count = await query.Events.QueryAllRawEvents().CountAsync(ct);
        return Results.Ok(new { eventCount = count });
    }
}
