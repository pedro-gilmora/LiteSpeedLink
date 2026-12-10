using FluentAssertions;
using SourceCrafter.LiteSpeedLink;
using Xunit;

namespace LiteSpeedLink.Tests;

public class ByteBudgetTest
{
    /// <summary>
    /// S2: el presupuesto de una conexion QUIC lo reservan a la vez los lectores de sus streams. Nunca pasa del limite y ninguna espera se
    /// pierde (antes leer y sumar no era atomico entre reservas, y con una bandera 0/1 una segunda espera podia no despertar nunca).
    /// </summary>
    [Fact]
    public async Task ConcurrentReserversNeverExceedTheLimitOrHang()
    {
        const int Limit = 1024 * 1024, Reservers = 8, Cycles = 20_000, MaxSize = 256 * 1024;
        var budget = new ByteBudget(Limit);
        // Una espera perdida no bloquea el test: la cancela el plazo y falla.
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        long inUse = 0, peak = 0;

        var reservers = Enumerable.Range(0, Reservers).Select(seed => Task.Run(async () =>
        {
            var random = new Random(seed);

            for (int i = 0; i < Cycles; i++)
            {
                int size = random.Next(1, MaxSize + 1);
                await budget.EnterAsync(size, deadline.Token);

                long now = Interlocked.Add(ref inUse, size);
                for (long seen = Volatile.Read(ref peak); now > seen; seen = Volatile.Read(ref peak))
                    if (Interlocked.CompareExchange(ref peak, now, seen) == seen) break;

                if ((i & 3) == 0) await Task.Yield();

                Interlocked.Add(ref inUse, -size);
                budget.Release(size);
            }
        })).ToArray();

        Func<Task> all = () => Task.WhenAll(reservers);
        await all.Should().NotThrowAsync("every waiter is woken by a later release");

        Interlocked.Read(ref peak).Should().BeLessThanOrEqualTo(Limit);
        // Todo devuelto: con el presupuesto vacio entra el limite entero sin esperar.
        budget.EnterAsync(Limit, default).IsCompleted.Should().BeTrue();
    }
}
