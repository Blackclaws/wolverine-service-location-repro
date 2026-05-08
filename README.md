# Wolverine UoW silent-loss repro

A Wolverine HTTP endpoint that delegates writes to a service which ctor-injects
`IDocumentSession` silently loses events — but only when a Wolverine middleware
on the same chain has a ctor dep with an opaque (lambda-factory) DI registration.

The repro keeps everything else identical and switches the middleware on/off
per-route, so you can see the codegen flip.

## Files

- `Program.cs` — Marten + Wolverine + four endpoints

## Inspect via codegen

```bash
dotnet run -- codegen preview -t WolverineHandlers
```

## The four endpoints

`WidgetService(IDocumentSession session)` is plain `AddScoped<I,T>`. The bug
trigger is `IGlobalUserContext`, registered as `AddScoped<I>(sp => …)`, used
as a ctor dep of `EmptyMiddleware`. The middleware is added with a
path-filter:

```csharp
opts.AddMiddleware<EmptyMiddleware>(
    chain => chain.RoutePattern!.RawText!.Contains("/with-middleware/", StringComparison.Ordinal));
```

### `POST /widgets/no-middleware/via-service`  ✅ events persist

```csharp
await using var documentSession = _outboxedSessionFactory.OpenSession(messageContext);
var widgetService = new WidgetService(documentSession);     // INLINE CTOR
var result = WidgetEndpoints.NoMw_ViaService(req, widgetService);
await documentSession.SaveChangesAsync(httpContext.RequestAborted);
```

`WidgetService` is ctor-built with the outboxed `documentSession`. Same
session writes and gets committed.

### `POST /widgets/no-middleware/via-service-and-session`  ✅ events persist

```csharp
var widgetService = new WidgetService(documentSession);
var result = WidgetEndpoints.NoMw_ViaServiceAndSession(req, widgetService, documentSession);
await documentSession.SaveChangesAsync(...);
```

Same as above plus the session also flows in as a method parameter.

### `POST /widgets/with-middleware/via-service`  ❌ events lost

```csharp
await using var serviceScope = _serviceScopeFactory.CreateAsyncScope();
/* opaque lambda factory … requires service location */
var globalUserContext = ...GetRequiredService<IGlobalUserContext>(serviceScope.ServiceProvider);
var widgetService    = ...GetRequiredService<IWidgetService>(serviceScope.ServiceProvider);
await using var documentSession = _outboxedSessionFactory.OpenSession(messageContext);
var emptyMiddleware = new EmptyMiddleware(globalUserContext);
emptyMiddleware.Before();
var result = WidgetEndpoints.WithMw_ViaService(req, widgetService);
await documentSession.SaveChangesAsync(...);
```

Same `WidgetService`, same Marten config, same DI graph — but `widgetService`
is now `GetRequiredService<…>(serviceScope.ServiceProvider)`. DI builds the
service with whatever the DI scope hands out for `IDocumentSession`, which
goes through Marten's lambda factory → `DefaultSessionFactory.OpenSession()` —
a vanilla session, no outbox. The service writes events to that session.
`documentSession` (the outboxed one) gets `SaveChangesAsync` — empty. Scope
disposes. The session that received the writes is disposed unsaved.

### `POST /widgets/with-middleware/via-service-and-session`  ❌ events still lost

```csharp
var widgetService = ...GetRequiredService<IWidgetService>(serviceScope.ServiceProvider);
await using var documentSession = _outboxedSessionFactory.OpenSession(messageContext);
var globalUserContext = ...GetRequiredService<IGlobalUserContext>(...);
var emptyMiddleware = new EmptyMiddleware(globalUserContext);
emptyMiddleware.Before();
var result = WidgetEndpoints.WithMw_ViaServiceAndSession(req, widgetService, documentSession);
await documentSession.SaveChangesAsync(...);
```

Adding `IDocumentSession` to the endpoint signature does **not** rescue the
service. `widgetService` is still service-located and still gets a different
session via DI. `documentSession` (passed in as a parameter) is committed but
empty. Service writes are still lost.

The only thing that survives the cascade is code that writes through the
`IDocumentSession` parameter on the endpoint method directly (see
`/widgets/with-middleware/direct-session`).

## Why the middleware flips it

`ServiceCollectionServerVariableSource.ReplaceVariables`
(`jasperfx/src/JasperFx/CodeGeneration/Services/ServiceCollectionServerVariableSource.cs:107-128`):

```csharp
var requiresLocation = _standins.Where(x => x.Plan.RequiresServiceProvider(method)).ToArray();
if (_usesScopedContainerDirectly || requiresLocation.Any())
{
    ...
    useServiceProvider(method);   // routes ALL standins through GetRequiredService
}
else
{
    useInlineConstruction(method);
}
```

The decision is collective. **Any** standin that needs the service provider
forces **every** standin on that method through `GetRequiredService` from a
nested DI scope.

Without the middleware, the only standin on the method is `IWidgetService`,
and its `IDocumentSession` ctor dep finds the outside variable produced by
`SessionVariableSource` (Wolverine's `OpenMartenSessionFrame`). Escape hatch
in `ServicePlan.RequiresServiceProvider` (`ServicePlan.cs:23-29`) returns
false → inline construction.

With the middleware, `EmptyMiddleware`'s `IGlobalUserContext` standin is on
the method too. `IGlobalUserContext` is registered with a lambda factory →
`ServiceFamily.cs:96-99` returns `ServiceLocationPlan` →
`requiresServiceProvider = true`. One standin needing service provider tips
the collective decision. The service-locator path runs over every standin —
so `IWidgetService` is service-located too, even though its escape hatch
would have fired if it were the only standin.

DI then resolves `IDocumentSession` for `WidgetService` via Marten's lambda
factory (`marten/src/Marten/MartenServiceCollectionExtensions.cs:225`):

```csharp
services.AddScoped(s => s.GetRequiredService<ISessionFactory>().OpenSession());
```

That returns a vanilla session from `DefaultSessionFactory.OpenSession()` —
not the outboxed one. `IntegrateWithWolverine` does **not** replace
`ISessionFactory`; it only adds `OutboxedSessionFactory` as a separate
singleton (`wolverine/src/Persistence/Wolverine.Marten/WolverineOptionsMartenExtensions.cs:141`),
used by the codegen-emitted `_outboxedSessionFactory.OpenSession(messageContext)`
call. Two distinct `IDocumentSession` instances per request: writes go to A,
the commit happens on B.
