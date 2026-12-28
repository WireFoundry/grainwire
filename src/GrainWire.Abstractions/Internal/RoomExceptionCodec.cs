using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Orleans.Serialization;
using Orleans.Serialization.Buffers;
using Orleans.Serialization.Codecs;
using Orleans.Serialization.Serializers;
using Orleans.Serialization.WireProtocol;

namespace GrainWire.Internal;

/// <summary>
/// Lets the exceptions of GrainWire's rooms cross a grain call: without a codec, the caller of a room's own grain method
/// gets Orleans' <see cref="CodecNotFoundException"/> in their place.
/// </summary>
/// <remarks>
/// It writes them as Orleans writes the exceptions of .NET, a form that every process can read, and not in one of their own
/// (<c>[GenerateSerializer]</c>), which a silo of 0.1.0-preview.2 or earlier cannot: that fails there, and can hold up the
/// messages behind it. The form has an exception's type, message, stack trace, inner exception and
/// <see cref="Exception.Data"/>, and nothing else, so an exception that says more keeps it in its data.
/// A rejection and an unknown command go by an alias that only later versions know. With <see cref="RollbackMode.None"/> a
/// room of 0.1.0-preview.2 or earlier trusts any exception of these two types to have changed nothing, so it must not get
/// them from another room: Orleans gives it an <c>UnavailableExceptionFallbackException</c> with the message instead.
/// </remarks>
/// <param name="exceptions">Orleans' codec, which writes and reads them.</param>
/// <param name="codecs">Knows which inner exceptions Orleans can write.</param>
internal sealed class RoomExceptionCodec(ExceptionCodec exceptions, IFieldCodecProvider codecs) : IGeneralizedCodec
{
    /// <summary>Lets Orleans find the codec: what needs it is the process that sends an exception, or passes one on.</summary>
    public static void Register(IServiceCollection services) =>
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IGeneralizedCodec, RoomExceptionCodec>());

    /// <inheritdoc />
    public bool IsSupportedType(Type type) =>
        type.Namespace is "GrainWire" or "GrainWire.Rules" && typeof(Exception).IsAssignableFrom(type);

    /// <inheritdoc />
    public void WriteField<TBufferWriter>(ref Writer<TBufferWriter> writer, uint fieldIdDelta, [AllowNull] Type expectedType, [AllowNull] object value)
        where TBufferWriter : IBufferWriter<byte> =>
        exceptions.WriteField(ref writer, fieldIdDelta, expectedType, value is Exception exception ? Writable(exception) : value);

    /// <inheritdoc />
    [return: MaybeNull]
    public object ReadValue<TInput>(ref Reader<TInput> reader, Field field) => ((IFieldCodec)exceptions).ReadValue(ref reader, field);

    /// <summary>
    /// The exception, or one that says the same when an exception inside it is of a type Orleans cannot write, such as one of
    /// a library: the whole answer would fail for it. A plain <see cref="Exception"/> that names the type stands in for that
    /// one, and every other cause is kept.
    /// </summary>
    private Exception Writable(Exception exception)
    {
        IFieldCodec? codec = codecs.TryGetCodec(exception.GetType());
        if (exception is AggregateException aggregate)
        {
            Exception[] causes = [.. aggregate.InnerExceptions.Select(Writable)];
            if (codec is not null && causes.SequenceEqual(aggregate.InnerExceptions, ReferenceEqualityComparer.Instance))
            {
                return exception;
            }

            // Its Message adds those of the causes to its own, which the copy does again.
            return Copy(new AggregateException(causes), exception, exception.GetType() == typeof(AggregateException),
                exceptions.GetObjectData(exception).GetString("Message"), causes.FirstOrDefault());
        }

        Exception? cause = exception.InnerException is { } inner ? Writable(inner) : null;
        if (codec is not null && ReferenceEquals(cause, exception.InnerException))
        {
            return exception;
        }

        // A type with a codec of its own can have more to it than a copy would get.
        bool sameType = codec is ExceptionCodec or RoomExceptionCodec;
        Exception copy = sameType ? (Exception)RuntimeHelpers.GetUninitializedObject(exception.GetType()) : new Exception();
        return Copy(copy, exception, sameType, exception.Message, cause);
    }

    private Exception Copy(Exception copy, Exception original, bool sameType, string? message, Exception? cause)
    {
        exceptions.SetBaseProperties(copy, sameType ? message : $"{original.GetType().FullName}: {message}",
            original.StackTrace, cause, original.HResult, sameType ? exceptions.GetDataProperty(original) : null);
        return copy;
    }
}
