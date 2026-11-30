using Microsoft.Extensions.Logging;
using Relay.Core.Configuration;
using Relay.Core.Logging;
using Relay.Core.Queue;
using Relay.Core.Security;

namespace Relay.Core.Inbound;

/// <summary>Dependencies shared by all inbound listeners.</summary>
public sealed class InboundServices
{
    public InboundServices(
        IRelayConfigProvider config,
        FileMessageQueue queue,
        MessageJournal journal,
        AuthLockoutTracker lockout,
        MessageLog messageLog,
        ILoggerFactory loggerFactory,
        TimeProvider time)
    {
        Config = config;
        Queue = queue;
        Journal = journal;
        Lockout = lockout;
        MessageLog = messageLog;
        LoggerFactory = loggerFactory;
        Time = time;
    }

    public IRelayConfigProvider Config { get; }

    public FileMessageQueue Queue { get; }

    public MessageJournal Journal { get; }

    public AuthLockoutTracker Lockout { get; }

    public MessageLog MessageLog { get; }

    public ILoggerFactory LoggerFactory { get; }

    public TimeProvider Time { get; }
}
