using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Horse.Messaging.Client;
using Horse.Messaging.Client.Annotations;
using Horse.Messaging.Client.Queues;
using Horse.Messaging.Client.Queues.Annotations;
using Horse.Messaging.Protocol;
using Horse.Messaging.Server.Queues;
using Horse.Messaging.Server.Queues.Delivery;
using Microsoft.Extensions.DependencyInjection;
using Test.Queues.Core;
using Xunit;

namespace Test.Queues.Exceptions;

#region Instance Tracker

public class RetryInstanceTracker
{
    public int AttemptCount;
    public int ConsumerCreated;
    public int DependencyCreated;
    public int DependencyDisposed;

    /// <summary>1-based attempt number that succeeds. Earlier attempts throw.</summary>
    public int SucceedOnAttempt = int.MaxValue;

    public readonly ConcurrentDictionary<int, byte> ConsumerIdsUsed = new();
    public readonly ConcurrentDictionary<int, byte> DependencyIdsUsed = new();
    public readonly ConcurrentBag<string> ConsumedMessages = new();
}

public class RetryInstanceTrackerAccessor(RetryInstanceTracker tracker)
{
    public RetryInstanceTracker Tracker { get; } = tracker;
}

/// <summary>
/// Disposable dependency injected into the consumer. Its id shows which scope served an attempt.
/// </summary>
public sealed class RetryInstanceDependency : IDisposable
{
    private readonly RetryInstanceTracker _tracker;

    public int Id { get; }

    public RetryInstanceDependency(RetryInstanceTrackerAccessor accessor)
    {
        _tracker = accessor.Tracker;
        Id = Interlocked.Increment(ref _tracker.DependencyCreated);
    }

    public void Dispose() => Interlocked.Increment(ref _tracker.DependencyDisposed);
}

#endregion

#region Models and Consumers

[QueueName("retry-instance-q")]
[QueueType(MessagingQueueType.RoundRobin)]
[Acknowledge(QueueAckDecision.WaitForAcknowledge)]
public class RetryInstanceModel
{
    public string Data { get; set; }
}

/// <summary>
/// DI consumer that records which consumer and dependency instance served each attempt.
/// </summary>
[AutoAck]
[AutoNack(NegativeReason.Error)]
[Retry(3, 10)]
public class InstanceTrackingRetryConsumer : IQueueConsumer<RetryInstanceModel>
{
    private readonly RetryInstanceTracker _tracker;
    private readonly RetryInstanceDependency _dependency;
    private readonly int _id;

    public InstanceTrackingRetryConsumer(RetryInstanceTrackerAccessor accessor, RetryInstanceDependency dependency)
    {
        _tracker = accessor.Tracker;
        _dependency = dependency;
        _id = Interlocked.Increment(ref _tracker.ConsumerCreated);
    }

    public Task Consume(ConsumeContext<RetryInstanceModel> context)
    {
        int attempt = Interlocked.Increment(ref _tracker.AttemptCount);
        _tracker.ConsumerIdsUsed.TryAdd(_id, 0);
        _tracker.DependencyIdsUsed.TryAdd(_dependency.Id, 0);

        if (attempt < _tracker.SucceedOnAttempt)
            throw new InvalidOperationException("Retry instance test error");

        _tracker.ConsumedMessages.Add(context.Model.Data);
        return Task.CompletedTask;
    }
}

/// <summary>
/// Consumer registered through QueueConsumerRegistrar without a handler factory.
/// The registrar creates a single instance with Activator, so state is tracked statically per message.
/// </summary>
[AutoAck]
public class NoFactoryConsumer : IQueueConsumer<RetryInstanceModel>
{
    public static readonly ConcurrentBag<string> Consumed = new();

    public Task Consume(ConsumeContext<RetryInstanceModel> context)
    {
        Consumed.Add(context.Model.Data);
        return Task.CompletedTask;
    }
}

/// <summary>
/// Retrying consumer registered without a handler factory. Always throws.
/// </summary>
[AutoAck]
[AutoNack(NegativeReason.Error)]
[Retry(3, 10)]
public class NoFactoryRetryConsumer : IQueueConsumer<RetryInstanceModel>
{
    private static int _nextId;

    /// <summary>Message data → instance id used by each attempt.</summary>
    public static readonly ConcurrentDictionary<string, ConcurrentQueue<int>> AttemptsByMessage = new();

    private readonly int _id = Interlocked.Increment(ref _nextId);

    public Task Consume(ConsumeContext<RetryInstanceModel> context)
    {
        AttemptsByMessage.GetOrAdd(context.Model.Data, _ => new ConcurrentQueue<int>()).Enqueue(_id);
        throw new InvalidOperationException("Retry instance test error");
    }
}

/// <summary>
/// Failing consumer registered without a handler factory. The error path must run
/// (message moved to the error queue) even though the client has no service provider.
/// </summary>
[AutoNack(NegativeReason.Error)]
[MoveOnError("retry-instance-error-q")]
public class NoFactoryMoveOnErrorConsumer : IQueueConsumer<RetryInstanceModel>
{
    public Task Consume(ConsumeContext<RetryInstanceModel> context)
    {
        throw new InvalidOperationException("No factory error path test");
    }
}

#endregion

/// <summary>
/// Tests consumer instance and scope lifecycle across [Retry] attempts,
/// controlled by QueueOperator.CreateNewConsumerInstanceOnRetry,
/// and consumers registered without a handler factory.
/// </summary>
public class RetryConsumerInstanceTest
{
    #region Helpers

    private static async Task<HorseClient> BuildWorker(int port, RetryInstanceTracker tracker, ServiceLifetime lifetime, bool? newInstanceOnRetry)
    {
        ServiceCollection services = new();
        services.AddSingleton(new RetryInstanceTrackerAccessor(tracker));

        if (lifetime == ServiceLifetime.Scoped)
            services.AddScoped<RetryInstanceDependency>();
        else
            services.AddTransient<RetryInstanceDependency>();

        HorseClientBuilder builder = new(services);
        builder.AddHost($"horse://localhost:{port}");
        builder.SetClientType("retry-instance-worker");
        builder.AutoSubscribe(true);

        if (newInstanceOnRetry.HasValue)
            builder.UseNewConsumerInstanceOnRetry(newInstanceOnRetry.Value);

        if (lifetime == ServiceLifetime.Scoped)
            builder.AddScopedConsumer<InstanceTrackingRetryConsumer>();
        else
            builder.AddTransientConsumer<InstanceTrackingRetryConsumer>();

        HorseClient client = builder.Build();
        await client.ConnectAsync();
        Assert.True(client.IsConnected);
        return client;
    }

    private static async Task<HorseClient> BuildNoFactoryWorker<TConsumer>(int port, bool newInstanceOnRetry)
        where TConsumer : class
    {
        HorseClient client = new();
        client.Queue.CreateNewConsumerInstanceOnRetry = newInstanceOnRetry;

        QueueConsumerRegistrar registrar = new(client.Queue);
        registrar.RegisterConsumer<TConsumer>();

        await client.ConnectAsync($"horse://localhost:{port}");
        Assert.True(client.IsConnected);

        HorseResult subscribed = await client.Queue.Subscribe("retry-instance-q", true);
        Assert.Equal(HorseResultCode.Ok, subscribed.Code);
        return client;
    }

    private static async Task<HorseClient> ConnectRaw(int port)
    {
        HorseClient c = new();
        c.AutoAcknowledge = true;
        c.ResponseTimeout = TimeSpan.FromSeconds(10);
        await c.ConnectAsync($"horse://localhost:{port}");
        Assert.True(c.IsConnected);
        return c;
    }

    private static async Task Push(int port, string data)
    {
        HorseClient producer = await ConnectRaw(port);
        IHorseQueueBus bus = new HorseQueueBus(producer);
        await bus.Push("retry-instance-q", new RetryInstanceModel { Data = data }, false, CancellationToken.None);
        producer.Disconnect();
    }

    private static async Task WaitUntil(Func<bool> condition, int timeoutMs = 10_000)
    {
        int elapsed = 0;
        while (!condition() && elapsed < timeoutMs)
        {
            await Task.Delay(50);
            elapsed += 50;
        }
    }

    private static async Task<QueueTestContext> CreateContext(string mode)
    {
        return await QueueTestServer.Create(mode, o =>
        {
            o.Type = QueueType.RoundRobin;
            o.Acknowledge = QueueAckDecision.WaitForAcknowledge;
            o.CommitWhen = CommitWhen.AfterReceived;
            o.AutoQueueCreation = true;
            o.AcknowledgeTimeout = TimeSpan.FromSeconds(10);
            o.PutBack = PutBackDecision.No;
        });
    }

    #endregion

    #region Scoped Consumer

    [Theory]
    [InlineData("memory")]
    [InlineData("persistent")]
    public async Task Scoped_NewInstanceOnRetry_EachAttemptGetsNewInstanceAndScope(string mode)
    {
        await using var ctx = await CreateContext(mode);
        try
        {
            RetryInstanceTracker tracker = new();
            HorseClient worker = await BuildWorker(ctx.Port, tracker, ServiceLifetime.Scoped, true);
            await Task.Delay(500);

            await Push(ctx.Port, "scoped-new-instance");

            await WaitUntil(() => tracker.AttemptCount >= 3 && tracker.DependencyDisposed >= 3, 5_000);
            await Task.Delay(200);

            Assert.Equal(3, tracker.AttemptCount);
            Assert.Equal(3, tracker.ConsumerIdsUsed.Count);
            Assert.Equal(3, tracker.DependencyIdsUsed.Count);
            Assert.Equal(3, tracker.DependencyCreated);
            Assert.Equal(3, tracker.DependencyDisposed);
            Assert.Empty(tracker.ConsumedMessages);

            worker.Disconnect();
        }
        finally
        {
            await ctx.Server.StopAsync();
        }
    }

    [Theory]
    [InlineData("memory")]
    [InlineData("persistent")]
    public async Task Scoped_DefaultSetting_AllAttemptsShareInstanceAndScope(string mode)
    {
        await using var ctx = await CreateContext(mode);
        try
        {
            RetryInstanceTracker tracker = new();
            HorseClient worker = await BuildWorker(ctx.Port, tracker, ServiceLifetime.Scoped, null);
            Assert.False(worker.Queue.CreateNewConsumerInstanceOnRetry);
            await Task.Delay(500);

            await Push(ctx.Port, "scoped-default");

            await WaitUntil(() => tracker.AttemptCount >= 3 && tracker.DependencyDisposed >= 1, 5_000);
            await Task.Delay(200);

            Assert.Equal(3, tracker.AttemptCount);
            Assert.Single(tracker.ConsumerIdsUsed);
            Assert.Single(tracker.DependencyIdsUsed);
            Assert.Equal(1, tracker.DependencyCreated);
            Assert.Equal(1, tracker.DependencyDisposed);

            worker.Disconnect();
        }
        finally
        {
            await ctx.Server.StopAsync();
        }
    }

    [Theory]
    [InlineData("memory")]
    [InlineData("persistent")]
    public async Task Scoped_NewInstanceOnRetry_SucceedsOnSecondAttemptWithNewInstance(string mode)
    {
        await using var ctx = await CreateContext(mode);
        try
        {
            RetryInstanceTracker tracker = new() { SucceedOnAttempt = 2 };
            HorseClient worker = await BuildWorker(ctx.Port, tracker, ServiceLifetime.Scoped, true);
            await Task.Delay(500);

            await Push(ctx.Port, "scoped-second-attempt");

            await WaitUntil(() => tracker.ConsumedMessages.Count >= 1 && tracker.DependencyDisposed >= 2, 5_000);
            await Task.Delay(200);

            Assert.Equal(2, tracker.AttemptCount);
            Assert.Equal(2, tracker.ConsumerIdsUsed.Count);
            Assert.Equal(2, tracker.DependencyIdsUsed.Count);
            Assert.Equal(2, tracker.DependencyDisposed);
            Assert.Single(tracker.ConsumedMessages);
            Assert.Equal("scoped-second-attempt", tracker.ConsumedMessages.First());

            worker.Disconnect();
        }
        finally
        {
            await ctx.Server.StopAsync();
        }
    }

    #endregion

    #region Transient Consumer

    [Theory]
    [InlineData("memory")]
    [InlineData("persistent")]
    public async Task Transient_NewInstanceOnRetry_EachAttemptGetsNewInstance(string mode)
    {
        await using var ctx = await CreateContext(mode);
        try
        {
            RetryInstanceTracker tracker = new();
            HorseClient worker = await BuildWorker(ctx.Port, tracker, ServiceLifetime.Transient, true);
            await Task.Delay(500);

            await Push(ctx.Port, "transient-new-instance");

            await WaitUntil(() => tracker.AttemptCount >= 3, 5_000);
            await Task.Delay(200);

            Assert.Equal(3, tracker.AttemptCount);
            Assert.Equal(3, tracker.ConsumerIdsUsed.Count);
            Assert.Equal(3, tracker.DependencyIdsUsed.Count);

            worker.Disconnect();
        }
        finally
        {
            await ctx.Server.StopAsync();
        }
    }

    #endregion

    #region Registered Without Handler Factory

    [Theory]
    [InlineData("memory")]
    [InlineData("persistent")]
    public async Task NoFactory_ConsumerConsumesMessage(string mode)
    {
        await using var ctx = await CreateContext(mode);
        try
        {
            string data = $"no-factory-{Guid.NewGuid():N}";
            HorseClient worker = await BuildNoFactoryWorker<NoFactoryConsumer>(ctx.Port, false);
            await Task.Delay(300);

            await Push(ctx.Port, data);

            await WaitUntil(() => NoFactoryConsumer.Consumed.Contains(data), 5_000);

            Assert.Contains(data, NoFactoryConsumer.Consumed);

            worker.Disconnect();
        }
        finally
        {
            await ctx.Server.StopAsync();
        }
    }

    [Theory]
    [InlineData("memory")]
    [InlineData("persistent")]
    public async Task NoFactory_NewInstanceOnRetry_KeepsSameInstance(string mode)
    {
        await using var ctx = await CreateContext(mode);
        try
        {
            string data = $"no-factory-retry-{Guid.NewGuid():N}";
            HorseClient worker = await BuildNoFactoryWorker<NoFactoryRetryConsumer>(ctx.Port, true);
            await Task.Delay(300);

            await Push(ctx.Port, data);

            await WaitUntil(() => NoFactoryRetryConsumer.AttemptsByMessage.TryGetValue(data, out var q) && q.Count >= 3, 5_000);
            await Task.Delay(200);

            Assert.True(NoFactoryRetryConsumer.AttemptsByMessage.TryGetValue(data, out ConcurrentQueue<int> attempts));
            Assert.Equal(3, attempts.Count);
            Assert.Single(attempts.Distinct());

            worker.Disconnect();
        }
        finally
        {
            await ctx.Server.StopAsync();
        }
    }

    [Theory]
    [InlineData("memory")]
    [InlineData("persistent")]
    public async Task NoFactory_ConsumerThrows_ErrorPathRunsWithErrorLoggingEnabled(string mode)
    {
        await using var ctx = await CreateContext(mode);
        try
        {
            HorseClient worker = await BuildNoFactoryWorker<NoFactoryMoveOnErrorConsumer>(ctx.Port, false);
            Assert.True(worker.Queue.LogErrors);

            ConcurrentBag<Exception> clientErrors = new();
            worker.Error += (_, e, _) => clientErrors.Add(e);
            await Task.Delay(300);

            await Push(ctx.Port, "no-factory-error-path");

            await WaitUntil(() =>
            {
                HorseQueue q = ctx.Rider.Queue.Find("retry-instance-error-q");
                return q != null && q.Manager.MessageStore.Count() >= 1;
            }, 5_000);
            await Task.Delay(200);

            HorseQueue errorQueue = ctx.Rider.Queue.Find("retry-instance-error-q");
            Assert.NotNull(errorQueue);
            Assert.Equal(1, errorQueue.Manager.MessageStore.Count());
            Assert.Empty(clientErrors);

            worker.Disconnect();
        }
        finally
        {
            await ctx.Server.StopAsync();
        }
    }

    #endregion
}
