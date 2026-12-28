using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MongoDB.AgentFramework.Internal;
using MongoDB.Driver;

namespace MongoDB.AgentFramework;

/// <summary>
/// Adds MongoDB components to a service collection, from
/// <c>services.AddMongoDBAgentFramework(...)</c>.
/// </summary>
/// <remarks>
/// <para>
/// Each component is a singleton of its own type, and is listed as an <see cref="IMongoDBIndexSetup"/>. The Agent
/// Framework base types, such as <c>AIContextProvider</c>, are not registered: give the component to the agent by its
/// own type.
/// </para>
/// <para>
/// A name registers a keyed singleton, so that an application can have several of one type. The options are the named
/// options of the same name, so <c>services.Configure&lt;TOptions&gt;(name, section)</c> binds them from
/// configuration. Adding a component again configures the same one.
/// </para>
/// </remarks>
public sealed class MongoDBAgentFrameworkBuilder
{
    private readonly Func<IServiceProvider, IMongoDatabase> _database;

    internal MongoDBAgentFrameworkBuilder(IServiceCollection services, Func<IServiceProvider, IMongoDatabase> database)
    {
        Services = services;
        _database = database;
    }

    /// <summary>The services this builder adds to.</summary>
    public IServiceCollection Services { get; }

    /// <summary>Adds a <see cref="MongoDBChatHistoryProvider"/>.</summary>
    public MongoDBAgentFrameworkBuilder AddChatHistory(Action<MongoDBChatHistoryProviderOptions> configure) =>
        AddChatHistory(null, configure, named: false);

    /// <summary>
    /// Adds a <see cref="MongoDBChatHistoryProvider"/> keyed by <paramref name="name"/>, which is also its
    /// <c>AgentId</c> unless one is set.
    /// </summary>
    public MongoDBAgentFrameworkBuilder AddChatHistory(string name, Action<MongoDBChatHistoryProviderOptions> configure) =>
        AddChatHistory(name, configure, named: true);

    /// <summary>
    /// Adds a <see cref="MongoDBMemoryProvider"/>. The embedding generator, which is not needed with
    /// <see cref="MongoDBMemoryProviderOptions.AutoEmbedModel"/>, comes from the services.
    /// </summary>
    public MongoDBAgentFrameworkBuilder AddMemory(Action<MongoDBMemoryProviderOptions> configure) =>
        AddMemory(null, configure, named: false);

    /// <summary>
    /// Adds a <see cref="MongoDBMemoryProvider"/> keyed by <paramref name="name"/>. The name is not its <c>AgentId</c>,
    /// which would narrow what it recalls.
    /// </summary>
    public MongoDBAgentFrameworkBuilder AddMemory(string name, Action<MongoDBMemoryProviderOptions> configure) =>
        AddMemory(name, configure, named: true);

    /// <summary>Adds a <see cref="MongoDBAgentSessionStore"/>.</summary>
    public MongoDBAgentFrameworkBuilder AddSessionStore(Action<MongoDBAgentSessionStoreOptions> configure) =>
        AddSessionStore(null, configure, named: false);

    /// <summary>
    /// Adds a <see cref="MongoDBAgentSessionStore"/> keyed by <paramref name="name"/>, which is also its
    /// <c>AgentId</c> unless one is set.
    /// </summary>
    public MongoDBAgentFrameworkBuilder AddSessionStore(string name, Action<MongoDBAgentSessionStoreOptions> configure) =>
        AddSessionStore(name, configure, named: true);

    /// <summary>
    /// Adds a <see cref="MongoDBRetriever"/>. The embedding generator, which is not needed for full-text search or with
    /// <see cref="MongoDBRetrieverOptions.AutoEmbedModel"/>, comes from the services.
    /// </summary>
    public MongoDBAgentFrameworkBuilder AddRetriever(Action<MongoDBRetrieverOptions> configure) =>
        AddRetriever(null, configure, named: false);

    /// <summary>Adds a <see cref="MongoDBRetriever"/> keyed by <paramref name="name"/>.</summary>
    public MongoDBAgentFrameworkBuilder AddRetriever(string name, Action<MongoDBRetrieverOptions> configure) =>
        AddRetriever(name, configure, named: true);

    /// <summary>Adds a <see cref="MongoDBCheckpointStore"/>.</summary>
    public MongoDBAgentFrameworkBuilder AddCheckpointStore(Action<MongoDBCheckpointStoreOptions> configure) =>
        AddCheckpointStore(null, configure, named: false);

    /// <summary>Adds a <see cref="MongoDBCheckpointStore"/> keyed by <paramref name="name"/>.</summary>
    public MongoDBAgentFrameworkBuilder AddCheckpointStore(string name, Action<MongoDBCheckpointStoreOptions> configure) =>
        AddCheckpointStore(name, configure, named: true);

    /// <summary>
    /// Keeps the large files of every <see cref="MongoDBChatHistoryProvider"/>, <see cref="MongoDBAgentSessionStore"/> and
    /// <see cref="MongoDBCheckpointStore"/> added here in GridFS, in the database the components use, unless its options set
    /// <c>Attachments</c> themselves.
    /// </summary>
    /// <param name="bucketName">What the names of the two GridFS collections start with.</param>
    public MongoDBAgentFrameworkBuilder StoreAttachmentsInGridFS(
        string bucketName = MongoDBGridFSAttachments.DefaultBucketName)
    {
        OptionChecks.RequireArgument(bucketName, nameof(bucketName));
        PostConfigureAll<MongoDBChatHistoryProviderOptions>((options, store) => options.Attachments ??= store());
        PostConfigureAll<MongoDBAgentSessionStoreOptions>((options, store) => options.Attachments ??= store());
        PostConfigureAll<MongoDBCheckpointStoreOptions>((options, store) => options.Attachments ??= store());
        return this;

        void PostConfigureAll<TOptions>(Action<TOptions, Func<MongoDBAttachmentStore>> configure)
            where TOptions : class =>
            Services.AddSingleton<IPostConfigureOptions<TOptions>>(services => new PostConfigureOptions<TOptions>(
                name: null,
                options => configure(options, () => new MongoDBGridFSAttachments(_database(services), bucketName))));
    }

    /// <summary>
    /// Once the host has started, deletes the files that nothing refers to, with the
    /// <c>DeleteUnreferencedAttachmentsAsync</c> of every component added here that keeps files. Starting waits for it. A
    /// failure is logged and the host runs on.
    /// </summary>
    public MongoDBAgentFrameworkBuilder DeleteUnreferencedAttachmentsOnStartup()
    {
        Services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, AttachmentCleanupService>());
        return this;
    }

    /// <summary>
    /// Creates the missing indexes of every <see cref="IMongoDBIndexSetup"/> when the host starts, and waits for them.
    /// The host does not finish starting until they are ready. Of this and <see cref="ValidateIndexesOnStartup"/>, the
    /// last call wins.
    /// </summary>
    /// <remarks>Without a <c>Progress</c>, each state of a wait is logged.</remarks>
    public MongoDBAgentFrameworkBuilder EnsureIndexesOnStartup() => EnsureIndexesOnStartup(static _ => { });

    /// <summary><see cref="EnsureIndexesOnStartup()"/> with setup options.</summary>
    public MongoDBAgentFrameworkBuilder EnsureIndexesOnStartup(Action<MongoDBIndexSetupOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        Services.Configure(configure);
        return OnStartup(ensure: true);
    }

    /// <summary>
    /// Checks the indexes of every <see cref="IMongoDBIndexSetup"/> when the host starts, and stops it from starting if
    /// one is missing, differs or is not ready. It changes nothing. Of this and
    /// <see cref="EnsureIndexesOnStartup()"/>, the last call wins.
    /// </summary>
    public MongoDBAgentFrameworkBuilder ValidateIndexesOnStartup() => OnStartup(ensure: false);

    private MongoDBAgentFrameworkBuilder OnStartup(bool ensure)
    {
        Services.Configure<IndexStartupOptions>(options => options.Ensure = ensure);
        Services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, IndexStartupService>());
        return this;
    }

    private MongoDBAgentFrameworkBuilder AddChatHistory(
        string? name, Action<MongoDBChatHistoryProviderOptions> configure, bool named)
    {
        Add(name, configure, named, (services, options, loggers) =>
            new MongoDBChatHistoryProvider(_database(services), options, loggers));
        if (named)
        {
            Services.PostConfigure<MongoDBChatHistoryProviderOptions>(name, options => options.AgentId ??= name);
        }

        return this;
    }

    private MongoDBAgentFrameworkBuilder AddMemory(
        string? name, Action<MongoDBMemoryProviderOptions> configure, bool named) =>
        Add(name, configure, named, (services, options, loggers) => new MongoDBMemoryProvider(
            _database(services),
            options.AutoEmbedModel is null
                ? services.GetRequiredService<IEmbeddingGenerator<string, Embedding<float>>>()
                : null,
            options,
            loggers));

    private MongoDBAgentFrameworkBuilder AddSessionStore(
        string? name, Action<MongoDBAgentSessionStoreOptions> configure, bool named)
    {
        Add(name, configure, named, (services, options, loggers) =>
            new MongoDBAgentSessionStore(_database(services), options, loggers));
        if (named)
        {
            Services.PostConfigure<MongoDBAgentSessionStoreOptions>(name, options => options.AgentId ??= name);
        }

        return this;
    }

    private MongoDBAgentFrameworkBuilder AddRetriever(
        string? name, Action<MongoDBRetrieverOptions> configure, bool named) =>
        Add(name, configure, named, (services, options, loggers) => new MongoDBRetriever(
            _database(services),
            services.GetService<IEmbeddingGenerator<string, Embedding<float>>>(),
            options,
            loggers));

    private MongoDBAgentFrameworkBuilder AddCheckpointStore(
        string? name, Action<MongoDBCheckpointStoreOptions> configure, bool named) =>
        Add(name, configure, named, (services, options, loggers) =>
            new MongoDBCheckpointStore(_database(services), options, loggers));

    private MongoDBAgentFrameworkBuilder Add<TComponent, TOptions>(
        string? name,
        Action<TOptions> configure,
        bool named,
        Func<IServiceProvider, TOptions, ILoggerFactory?, TComponent> create)
        where TComponent : class, IMongoDBIndexSetup
        where TOptions : class
    {
        if (named)
        {
            OptionChecks.RequireArgument(name, nameof(name));
        }

        ArgumentNullException.ThrowIfNull(configure);
        string optionsName = name ?? Options.DefaultName;
        Services.Configure(optionsName, configure);
        if (Services.Any(service => service.ServiceType == typeof(TComponent) && Equals(service.ServiceKey, name)))
        {
            return this;
        }

        TComponent Create(IServiceProvider services) => create(
            services,
            services.GetRequiredService<IOptionsMonitor<TOptions>>().Get(optionsName),
            services.GetService<ILoggerFactory>());

        if (named)
        {
            Services.AddKeyedSingleton(name, (services, _) => Create(services));
            Services.AddSingleton<IMongoDBIndexSetup>(services => services.GetRequiredKeyedService<TComponent>(name));
        }
        else
        {
            Services.AddSingleton(Create);
            Services.AddSingleton<IMongoDBIndexSetup>(services => services.GetRequiredService<TComponent>());
        }

        return this;
    }
}
