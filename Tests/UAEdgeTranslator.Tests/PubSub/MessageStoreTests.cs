namespace Opc.Ua.Edge.Translator.Tests.PubSub
{
    using Opc.Ua.Edge.Translator.PubSub;
    using System;
    using System.Collections.Generic;
    using System.IO;
    using System.Linq;
    using System.Text;
    using System.Threading;
    using System.Threading.Tasks;
    using Xunit;

    public sealed class MessageStoreTests : IDisposable
    {
        private readonly TemporaryFolder _folder = new();

        public void Dispose() => _folder.Dispose();

        [Fact]
        public async Task Messages_are_forwarded_in_order_also_after_a_restart()
        {
            var store = new MessageStore(_folder.Path, 1000);
            store.Add("one"u8.ToArray());
            store.Add("two"u8.ToArray());
            File.WriteAllText(_folder.File("interrupted.json.tmp"), "half");

            var restarted = new MessageStore(_folder.Path, 1000);
            restarted.Add("three"u8.ToArray());
            Assert.Equal(3, restarted.Count);

            var sent = new List<string>();
            Assert.Equal(3, await restarted.ForwardAsync(payload =>
            {
                sent.Add(Encoding.UTF8.GetString(payload));
                return Task.CompletedTask;
            }, default));

            Assert.Equal(["one", "two", "three"], sent);
            Assert.Equal(0, restarted.Count);
            Assert.Empty(Directory.GetFiles(_folder.Path));
        }

        [Fact]
        public async Task The_oldest_messages_make_room_when_the_store_is_full()
        {
            var store = new MessageStore(_folder.Path, 10);
            foreach (string text in new[] { "aaaa", "bbbb", "cccc" })
            {
                store.Add(Encoding.UTF8.GetBytes(text));
            }

            Assert.Equal(2, store.Count);
            Assert.Equal(1, store.Dropped);

            var sent = new List<string>();
            await store.ForwardAsync(payload =>
            {
                sent.Add(Encoding.UTF8.GetString(payload));
                return Task.CompletedTask;
            }, default);
            Assert.Equal(["bbbb", "cccc"], sent);
        }

        [Fact]
        public void A_limit_of_zero_turns_the_store_off()
        {
            var store = new MessageStore(_folder.Path, 0);
            store.Add("lost"u8.ToArray());

            Assert.Equal(0, store.Count);
            Assert.Equal(1, store.Dropped);
            Assert.False(Directory.Exists(_folder.Path));
        }

        [Fact]
        public async Task Messages_stay_stored_while_the_broker_is_not_connected()
        {
            var store = new MessageStore(_folder.Path, 1000);
            store.Add("kept"u8.ToArray());
            for (int i = 0; i < 20; i++)
            {
                Assert.Equal(0, await store.ForwardAsync(_ => throw new BrokerNotConnectedException(), default));
            }

            Assert.Equal(1, store.Count);
        }

        [Fact]
        public async Task A_message_the_broker_keeps_refusing_is_given_up()
        {
            var store = new MessageStore(_folder.Path, 1000);
            store.Add("refused"u8.ToArray());
            store.Add("fine"u8.ToArray());
            Task Send(byte[] payload) => payload.Length == 7 ? throw new InvalidOperationException("too large") : Task.CompletedTask;

            for (int i = 0; i < 9; i++)
            {
                await store.ForwardAsync(Send, default);
            }

            Assert.Equal(2, store.Count);
            await store.ForwardAsync(Send, default);
            Assert.Equal(1, store.Count);
            Assert.Equal(1, store.Dropped);
            Assert.Equal(1, await store.ForwardAsync(Send, default));
        }

        [Fact]
        public async Task A_message_whose_file_disappeared_is_skipped()
        {
            var store = new MessageStore(_folder.Path, 1000);
            store.Add("gone"u8.ToArray());
            store.Add("there"u8.ToArray());
            File.Delete(Directory.GetFiles(_folder.Path).Order(StringComparer.Ordinal).First());

            Assert.Equal(1, await store.ForwardAsync(_ => Task.CompletedTask, default));
            Assert.Equal(1, store.Dropped);
        }

        [Fact]
        public async Task Only_one_caller_forwards_at_a_time()
        {
            var store = new MessageStore(_folder.Path, 1000);
            store.Add("slow"u8.ToArray());
            var hold = new TaskCompletionSource();
            Task<int> first = store.ForwardAsync(_ => hold.Task, default);

            Assert.Equal(0, await store.ForwardAsync(_ => Task.CompletedTask, default));
            hold.SetResult();
            Assert.Equal(1, await first);
        }

        [Fact]
        public async Task Stopping_keeps_the_message_that_was_being_sent()
        {
            var store = new MessageStore(_folder.Path, 1000);
            store.Add("kept"u8.ToArray());
            using var stopping = new CancellationTokenSource();
            Task<int> forwarding = store.ForwardAsync(_ => Task.Delay(Timeout.Infinite, stopping.Token), stopping.Token);
            await stopping.CancelAsync();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => forwarding);
            Assert.Equal(1, store.Count);
        }

        [Fact]
        public void A_folder_that_cannot_be_written_drops_the_message()
        {
            Directory.CreateDirectory(_folder.Path);
            File.WriteAllText(_folder.File("file"), string.Empty);
            var store = new MessageStore(_folder.File("file"), 1000);
            store.Add("lost"u8.ToArray());

            Assert.Equal(0, store.Count);
            Assert.Equal(1, store.Dropped);
        }
    }
}
