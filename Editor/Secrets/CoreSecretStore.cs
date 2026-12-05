using System;
using System.Threading;
using System.Threading.Tasks;

namespace DTech.Parley.Editor.Secrets
{
    internal sealed class CoreSecretStore : global::Parley.Core.ISecretStore
    {
        private readonly ISecretStore _store;

        public CoreSecretStore(ISecretStore store) => _store = store;

        public ValueTask<string> GetAsync(string key, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string value = _store.TryGet(key, out string secret) ? secret : null;
            return new ValueTask<string>(value);
        }

        public ValueTask SetAsync(string key, string value, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!_store.Set(key, value, out string error))
            {
                throw new InvalidOperationException(error);
            }

            return default;
        }

        public ValueTask DeleteAsync(string key, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            _store.Delete(key);
            return default;
        }
    }
}
