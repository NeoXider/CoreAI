using System;
using CoreAI.Localization;

namespace CoreAI.Hub
{
    /// <summary>
    /// Convenience base for <see cref="IHubPage"/> implementations. Stores <see cref="PageId"/>,
    /// <see cref="DisplayName"/>, and <see cref="Order"/> from the constructor and gives virtual no-op
    /// lifecycle hooks, so a page only overrides the ones it actually needs. <see cref="IHubPage"/> itself
    /// is unchanged — this is an optional convenience, not part of the public contract.
    /// </summary>
    public abstract class HubPageBase : IHubPage
    {
        private LocalizedCaption _caption;

        protected HubPageBase(string pageId, string displayName, int order)
        {
            PageId = pageId;
            DisplayName = displayName;
            Order = order;
        }

        /// <summary>
        /// Makes the default display name follow the host's active locale; an explicit name passed by
        /// the host stays fixed. Call once from the page constructor.
        /// </summary>
        protected void BindDisplayName(string key, string fallback)
        {
            _caption?.Dispose();
            _caption = new LocalizedCaption(key: key, fallback: fallback, apply: text => DisplayName = text);
        }

        /// <inheritdoc />
        public string PageId { get; }

        /// <inheritdoc />
        public string DisplayName { get; private set; }

        /// <inheritdoc />
        public int Order { get; }

        /// <inheritdoc />
        public abstract Func<object> CreatePageContent { get; }

        /// <inheritdoc />
        public virtual void OnActivated()
        {
        }

        /// <inheritdoc />
        public virtual void OnDeactivated()
        {
        }

        /// <inheritdoc />
        public virtual void OnDestroyed()
        {
            _caption?.Dispose();
            _caption = null;
        }
    }
}
