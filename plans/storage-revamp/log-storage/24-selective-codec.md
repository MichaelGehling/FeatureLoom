# LogStorage: selective codec

Sub-plan of [log-storage.md](../log-storage.md), step 2. Status: done.

Goal: store only selected members of a payload type and restore them. First priority small size, second speed. Members of unsupported types fall back to JSON.

## Design

- General part: `FeatureLoom.Serialization.SelectiveSerializer<T>`; `SelectiveLogEntryCodec<T>` is only the adapter. Byte format: [FileFormats.md §6.9](../../../FeatureLoom.Core/LogStorage/docs/FileFormats.md).
- Members are declared with a number, a getter and a setter. Numbers must be 1, 2, 3, ... in order, so a reordered declaration fails at once instead of assigning stored values to the wrong members. `Removed<V>(n)` keeps the number of a member that isn't stored anymore.
- One header bit per member instead of a tag byte. Default values need no further data.
- `float` / `double` are stored as decimal numbers if that restores exactly the same bits, otherwise raw.
- New members can be appended; old and new declarations read each other's data. Member types may only be widened within the same family.
- No format version in the payload (it would cost a byte per entry): the encoding of a member type must never change.

## Limits

- Undeclared members are lost. The payload isn't readable as text and can't be read without the declaration.
- At most 62 members. Enum members are set up with reflection (`MakeGenericType`).
- `DateOnly` / `TimeOnly` only in the .NET builds.

## Results

`LogPayloadCodecBenchmark`, .NET 11, short job (3 iterations, so the times are rough). Both codecs store all members.

Bytes per payload. The compressed columns are payloads only, in 64 KB blocks, without record headers:

| Payload | Codec | Plain | GZip | Zstd |
|---|---|---|---|---|
| Sample (7 primitives) | JSON | 142.9 | 23.6 | 22.4 |
| Sample | Selective | 24.9 | 18.1 | 18.5 |
| Message (mostly text) | JSON | 129.4 | 18.7 | 16.8 |
| Message | Selective | 72.2 | 18.4 | 17.2 |
| Tagged (2 numbers, JSON list) | JSON | 48.8 | 7.3 | 3.9 |
| Tagged | Selective | 22.6 | 6.1 | 6.1 |

Time per payload:

| Payload | JSON encode | Selective encode | JSON decode | Selective decode |
|---|---|---|---|---|
| Sample | 359 ns | 89 ns | 332 ns | 57 ns |
| Message | 105 ns | 63 ns | 283 ns | 79 ns |
| Tagged | 149 ns | 99 ns | 224 ns | 122 ns |

- Uncompressed: 17 to 56 % of the JSON size. Encoding 1.5 to 4 times, decoding 1.8 to 5.8 times as fast.
- Compressed: little is left of the advantage, and with Zstd two of three payloads are larger than JSON. Consecutive values are very regular in this test data (counters, repeating tags), which favors JSON plus compression; real data may differ.
- Consequence: the codec pays off for logs that stay uncompressed or are mostly active segments, for write volume and for speed. For the size of compressed archives alone it isn't worth it.

## Possible later

Each only with a concrete need: member declaration by expression (`Member(1, s => s.Value)`), constructor-based restore for immutable types, nested `SelectiveSerializer` as member codec.
