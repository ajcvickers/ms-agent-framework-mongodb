var builder = DistributedApplication.CreateBuilder(args);

// Atlas Local is one container with the database, full-text search and vector search. Persistent, so conversations and
// waiting refunds are still there after the app restarts.
var mongo = builder.AddContainer("mongodb", "mongodb/mongodb-atlas-local", "9.0.9-20261214T150340Z")
    .WithEndpoint(targetPort: 27017, name: "tcp", scheme: "mongodb")
    .WithLifetime(ContainerLifetime.Persistent);
var endpoint = mongo.GetEndpoint("tcp");

builder.AddDotnetProject("web", "../Web/CustomerSupport.Web.csproj")
    .WithEnvironment("ConnectionStrings__mongodb", ReferenceExpression.Create(
        $"mongodb://{endpoint.Property(EndpointProperty.HostAndPort)}/?directConnection=true"))
    .WithExternalHttpEndpoints()
    .WaitFor(mongo);

builder.Build().Run();
