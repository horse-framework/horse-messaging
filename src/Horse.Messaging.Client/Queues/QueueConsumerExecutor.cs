using System;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Horse.Messaging.Client.Interceptors;
using Horse.Messaging.Client.Internal;
using Horse.Messaging.Client.Queues.Annotations;
using Horse.Messaging.Client.Queues.Exceptions;
using Horse.Messaging.Protocol;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Horse.Messaging.Client.Queues;

internal class QueueConsumerExecutor<TModel> : ExecutorBase
{
    private readonly Type _consumerType;
    private readonly IQueueConsumer<TModel> _consumer;
    private readonly Func<IHandlerFactory> _consumerFactoryCreator;
    private QueueConsumerRegistration _registration;
    private MoveOnErrorAttribute _moveOnError;
    private InterceptorRunner _interceptorRunner;

    public QueueConsumerExecutor(Type consumerType, IQueueConsumer<TModel> consumer, Func<IHandlerFactory> consumerFactoryCreator)
    {
        _consumerType = consumerType;
        _consumer = consumer;
        _consumerFactoryCreator = consumerFactoryCreator;
    }

    public override void Resolve(object registration)
    {
        _registration = registration as QueueConsumerRegistration;
        _interceptorRunner = new InterceptorRunner(_registration!.InterceptorDescriptors);
        ResolveAttributes(_registration!.ConsumerType);
        MergeRetry(_registration.Retry);
        MergeSendExceptions(_registration.DefaultPushException,
            _registration.PushExceptions,
            _registration.DefaultPublishException,
            _registration.PublishExceptions);

        ResolveQueueAttributes();
    }

    private void ResolveQueueAttributes()
    {
        _moveOnError = _registration?.MoveOnError ?? _consumerType.GetCustomAttribute<MoveOnErrorAttribute>();

        if (_moveOnError != null && _registration != null)
        {
            _moveOnError.QueueName = _moveOnError.QueueName
                .Replace("{queueName}", _registration.QueueName)
                .Replace("{queue}", _registration.QueueName);
        }

        if (_registration?.AutoAck == true)
            SendPositiveResponse = true;
        else if (!SendPositiveResponse)
        {
            AutoAckAttribute ackAttribute = _consumerType.GetCustomAttribute<AutoAckAttribute>();
            SendPositiveResponse = ackAttribute != null;
        }

        if (_registration?.AutoNack == true)
        {
            SendNegativeResponse = true;
            NegativeReason = _registration.AutoNackReason;
        }
        else if (!SendNegativeResponse)
        {
            AutoNackAttribute nackAttribute = _consumerType.GetCustomAttribute<AutoNackAttribute>();
            SendNegativeResponse = nackAttribute != null;
            NegativeReason = nackAttribute?.Reason ?? NegativeReason.None;
        }
    }

    public override async Task Execute(HorseClient client, HorseMessage message, object model,
        CancellationToken cancellationToken)
    {
        TModel t = (TModel)model;
        int tryCount = Retry == null || Retry.Count == 0 ? 100 : Retry.Count;

        try
        {
            IHandlerFactory handlerFactory = null;
            if (_consumerFactoryCreator != null)
                handlerFactory = _consumerFactoryCreator();

            await Consume(message, t, client, handlerFactory, cancellationToken);

            if (SendPositiveResponse)
                await client.SendAck(message, cancellationToken);
        }
        catch (Exception e)
        {
            await ExecuteException(client, e, message, tryCount, cancellationToken);
        }
    }

    public override async Task ExecuteException(HorseClient client, Exception e, HorseMessage message, int tryCount, CancellationToken cancellationToken)
    {
        if (client.Queue.LogErrors)
        {
            // Provider is null for clients built without DI (QueueConsumerRegistrar without a handler factory)
            var logger = client.Provider?.GetService<ILogger<ExecutorBase>>();
            logger?.LogError(e, "Queue:{queue}, MessageId:{messageId}", message.Target, message.MessageId);
        }

        if (_moveOnError != null && !string.IsNullOrEmpty(_moveOnError.QueueName))
        {
            HorseMessage clone = message.Clone(true, true, client.UniqueIdGenerator.Create());
            var exDesc = ExceptionDescription.Create(client, message, e, tryCount);
            clone.SetStringAdditionalContent(System.Text.Json.JsonSerializer.Serialize(exDesc));
            clone.Type = MessageType.QueueMessage;

            if (!string.IsNullOrEmpty(_moveOnError.QueueTopic))
                clone.SetOrAddHeader(HorseHeaders.QUEUE_TOPIC, _moveOnError.QueueTopic);

            clone.SetTarget(_moveOnError.QueueName);

            var ack = await client.SendAsync(clone, true, cancellationToken);

            if (ack.Code == HorseResultCode.Ok)
                await client.SendAck(message, cancellationToken);
            else if (SendNegativeResponse)
                await SendNegativeAck(message, client, e, cancellationToken);
        }
        else if (SendNegativeResponse)
            await SendNegativeAck(message, client, e, cancellationToken);

        await SendExceptions(message, client, e);
    }

    private async Task Consume(HorseMessage message, TModel model, HorseClient client, IHandlerFactory handlerFactory, CancellationToken cancellationToken)
    {
        ProvidedHandler providedHandler = null;
        IQueueConsumer<TModel> consumer = null;
        try
        {
            if (_consumer == null)
            {
                providedHandler = handlerFactory.CreateHandler(_consumerType);
                consumer = (IQueueConsumer<TModel>)providedHandler.Service;
            }
            else
                consumer = _consumer;

            if (consumer == null)
                throw new NullReferenceException("Consumer not provided for " + typeof(TModel).FullName);

            var context = new ConsumeContext<TModel>(message, model, client, cancellationToken);
            if (Retry == null)
            {
                await _interceptorRunner.RunBeforeInterceptors(message, client, handlerFactory, cancellationToken);
                await consumer.Consume(context);
                await _interceptorRunner.RunAfterInterceptors(message, client, handlerFactory, cancellationToken);
                return;
            }

            int count = Retry.Count == 0 ? 100 : Retry.Count;
            for (int i = 0; i < count; i++)
            {
                try
                {
                    context.TryCount = i;

                    await _interceptorRunner.RunBeforeInterceptors(message, client, handlerFactory, cancellationToken);
                    await consumer.Consume(context);
                    await _interceptorRunner.RunAfterInterceptors(message, client, handlerFactory, cancellationToken);
                    return;
                }
                catch (Exception e)
                {
                    Type type = e.GetType();
                    if (Retry.IgnoreExceptions is { Length: > 0 })
                    {
                        if (Retry.IgnoreExceptions.Any(x => x.IsAssignableFrom(type)))
                            throw;
                    }

                    if (Retry.DelayBetweenRetries > 0)
                        await Task.Delay(Retry.DelayBetweenRetries, cancellationToken);

                    if (i == count - 1)
                        throw;

                    //get new consumer instance for next try
                    if (client.Queue.CreateNewConsumerInstanceOnRetry)
                    {
                        if (_consumer == null)
                        {
                            providedHandler?.Dispose();
                            providedHandler = handlerFactory.CreateHandler(_consumerType);
                            consumer = (IQueueConsumer<TModel>)providedHandler.Service;
                        }
                    }
                }
            }
        }
        finally
        {
            providedHandler?.Dispose();
        }
    }
}