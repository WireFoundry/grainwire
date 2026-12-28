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
    /// The exception, or one that says the same when an inner exception is of a type Orleans cannot write, such as one of a
    /// library: the whole answer would fail for it. A plain <see cref="Exception"/> that names the type stands in for that one.
    /// </summary>
    private Exception Writable(Exception exception)
    {
        bool known = codecs.TryGetCodec(exception.GetType()) is not null
            && (exception is not AggregateException aggregate || aggregate.InnerExceptions.All(inner => ReferenceEquals(Writable(inner), inner)));
        Exception? innerException = exception.InnerException is { } inside ? Writable(inside) : null;
        if (known && ReferenceEquals(innerException, exception.InnerException))
        {
            return exception;
        }

        // An aggregate is written with all of its inner exceptions, so it is replaced and keeps the first.
        bool sameType = known && exception is not AggregateException;
        Exception copy = sameType ? (Exception)RuntimeHelpers.GetUninitializedObject(exception.GetType()) : new Exception();
        exceptions.SetBaseProperties(copy, sameType ? exception.Message : $"{exception.GetType().FullName}: {exception.Message}",
            exception.StackTrace, innerException, exception.HResult, sameType ? exceptions.GetDataProperty(exception) : null);
        return copy;
    }
}
