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

    /// <summary>
    /// Revision S2: una reserva del limite entero solo cabe con el presupuesto vacio. Con 8 lectores que pasan cada cuerpo de 4 KB a un handler
    /// (que lo libera despues) y siguen con el siguiente, como los streams de una conexion, el presupuesto no se vaciaba nunca: entraba
    /// cualquiera que cupiese y la grande, despertada en cada liberacion, no cabia. Con alguien esperando ya no se adelanta nadie.
    /// </summary>
    [Fact]
    public async Task ALimitSizedReserverIsNotStarvedBySmallOnes()
    {
        const int Limit = 1024 * 1024, Small = 4096;
        var budget = new ByteBudget(Limit);
        using var stop = new CancellationTokenSource();

        var readers = Enumerable.Range(0, 8).Select(seed => Task.Run(async () =>
        {
            var random = new Random(seed);

            while (!stop.IsCancellationRequested)
            {
                await budget.EnterAsync(Small, default);
                int hops = random.Next(1, 64);
                _ = Task.Run(async () =>
                {
                    for (int i = 0; i < hops; i++) await Task.Yield();
                    budget.Release(Small);
                });
            }
        })).ToArray();

        await Task.Delay(100);

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        Func<Task> large = async () => await budget.EnterAsync(Limit, deadline.Token);
        await large.Should().NotThrowAsync("once a reserver waits, no later one overtakes it");

        budget.Release(Limit);
        stop.Cancel();
        await Task.WhenAll(readers).WaitAsync(TimeSpan.FromSeconds(5));
    }

    /// <summary>
    /// Mecanismo de lo anterior, determinista: con una reserva esperando, otra posterior que si cabria no se adelanta; las esperas entran en orden.
    /// </summary>
    [Fact]
    public async Task AWaitingReserverIsNotOvertaken()
    {
        var budget = new ByteBudget(100);
        budget.EnterAsync(60, default).IsCompleted.Should().BeTrue();

        var large = budget.EnterAsync(100, default).AsTask();
        var small = budget.EnterAsync(30, default).AsTask();
        large.IsCompleted.Should().BeFalse();
        small.IsCompleted.Should().BeFalse("30 + 60 fits, but a reserver was already waiting");

        budget.Release(60);
        await large.WaitAsync(TimeSpan.FromSeconds(5));
        await Task.Delay(100);
        small.IsCompleted.Should().BeFalse("the large reservation holds the whole budget");

        budget.Release(100);
        await small.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task ACancelledWaiterLeavesTheQueueAndLetsTheNextOneIn()
    {
        var budget = new ByteBudget(100);
        budget.EnterAsync(60, default).IsCompleted.Should().BeTrue();

        using var cancel = new CancellationTokenSource();
        var large = budget.EnterAsync(100, cancel.Token).AsTask();
        var small = budget.EnterAsync(30, default).AsTask();

        cancel.Cancel();
        Func<Task> waitLarge = () => large;
        await waitLarge.Should().ThrowAsync<OperationCanceledException>();
        await small.WaitAsync(TimeSpan.FromSeconds(5));

        budget.Release(60);
        budget.Release(30);
        budget.EnterAsync(100, default).IsCompleted.Should().BeTrue("a cancelled wait holds nothing");
    }
}
