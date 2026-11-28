using PanoramicData.SshServer.Messages;
using PanoramicData.SshServer.Messages.Connection;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace PanoramicData.SshServer.Services;

/// <summary>
/// Handles SSH connection service messages and channel management.
/// </summary>
public class ConnectionService : SshService
{
	private readonly Lock _lock = new();
	private readonly List<Channel> _channels = [];
	private readonly UserAuthArgs? _auth;
	private readonly BlockingCollection<ConnectionServiceMessage> _messageQueue = new(new ConcurrentQueue<ConnectionServiceMessage>());
	private readonly CancellationTokenSource _messageCts = new();

	private int _serverChannelCounter = -1;

	/// <summary>
	/// Initializes a new instance of the <see cref="ConnectionService"/> class.
	/// </summary>
	/// <param name="session">The SSH session.</param>
	/// <param name="auth">The user authentication arguments.</param>
	public ConnectionService(Session session, UserAuthArgs auth)
		: base(session)
	{
		ArgumentNullException.ThrowIfNull(auth);

		_auth = auth;

		Task.Run(MessageLoop);
	}

	/// <summary>
	/// Occurs when a command is opened.
	/// </summary>
	public event EventHandler<CommandRequestedArgs>? CommandOpened;

	/// <summary>
	/// Occurs when an environment variable is received.
	/// </summary>
	public event EventHandler<EnvironmentArgs>? EnvReceived;

	/// <summary>
	/// Occurs when a PTY request is received.
	/// </summary>
	public event EventHandler<PtyArgs>? PtyReceived;

	/// <summary>
	/// Occurs when a TCP forwarding request is received.
	/// </summary>
	public event EventHandler<TcpRequestArgs>? TcpForwardRequest;

	/// <summary>
	/// Occurs when a window change request is received.
	/// </summary>
	public event EventHandler<WindowChangeArgs>? WindowChange;

	/// <inheritdoc />
	protected internal override void CloseService()
	{
		_messageCts.Cancel();
		_messageCts.Dispose();

		lock (_lock)
		{
			foreach (var channel in _channels.ToArray())
			{
				channel.ForceClose();
			}
		}
	}

	internal void HandleMessageCore(ConnectionServiceMessage message)
	{
		if (message is ChannelWindowAdjustMessage channelWindowAdjustMessage)
		{
			HandleMessage(channelWindowAdjustMessage);
		}
		else
		{
			_messageQueue.Add(message);
		}
	}

	private void MessageLoop()
	{
		try
		{
			while (true)
			{
				Dispatch(_messageQueue.Take(_messageCts.Token));
			}
		}
		catch (OperationCanceledException)
		{
			// Expected when the service is closed via cancellation token
		}
	}

	private void Dispatch(ConnectionServiceMessage message)
	{
		switch (message)
		{
			case ChannelOpenMessage channelOpenMessage:
				HandleMessage(channelOpenMessage);
				break;
			case ChannelRequestMessage channelRequestMessage:
				HandleMessage(channelRequestMessage);
				break;
			case ChannelDataMessage channelDataMessage:
				HandleMessage(channelDataMessage);
				break;
			case ChannelEofMessage channelEofMessage:
				HandleMessage(channelEofMessage);
				break;
			case ChannelCloseMessage channelCloseMessage:
				HandleMessage(channelCloseMessage);
				break;
			case ShouldIgnoreMessage shouldIgnoreMessage:
				HandleMessage(shouldIgnoreMessage);
				break;
			default:
				throw new SshConnectionException(string.Format("Unknown message type: {0}.", message.GetType().Name));
		}
	}

	private void HandleMessage(ChannelOpenMessage message)
	{
		switch (message.ChannelType)
		{
			case "session":
				var msg = Message.LoadFrom<SessionOpenMessage>(message);
				HandleMessage(msg);
				break;
			case "direct-tcpip":
				var tcpMsg = Message.LoadFrom<DirectTcpIpMessage>(message);
				HandleMessage(tcpMsg);
				break;
			case "forwarded-tcpip":
				var forwardMsg = Message.LoadFrom<ForwardedTcpIpMessage>(message);
				HandleMessage(forwardMsg);
				break;
			default:
				_session.SendMessage(new ChannelOpenFailureMessage
				{
					RecipientChannel = message.SenderChannel,
					ReasonCode = ChannelOpenFailureReason.UnknownChannelType,
					Description = string.Format("Unknown channel type: {0}.", message.ChannelType),
				});
				throw new SshConnectionException(string.Format("Unknown channel type: {0}.", message.ChannelType));
		}
	}

	private static void HandleMessage(ShouldIgnoreMessage _)
	{
		// Intentionally empty: this message type is ignored per SSH protocol
	}

	private void HandleMessage(ForwardedTcpIpMessage message) => HandleForwardedTcpIpMessage(message);

	private void HandleMessage(DirectTcpIpMessage message) => HandleDirectTcpIpMessage(message);

	private void HandleMessage(ChannelRequestMessage message)
	{
		switch (message.RequestType)
		{
			case "exec":
				HandleMessage(Message.LoadFrom<CommandRequestMessage>(message));
				break;
			case "shell":
				HandleMessage(Message.LoadFrom<ShellRequestMessage>(message));
				break;
			case "pty-req":
				HandleMessage(Message.LoadFrom<PtyRequestMessage>(message));
				break;
			case "env":
				HandleMessage(Message.LoadFrom<EnvMessage>(message));
				break;
			case "subsystem":
				HandleMessage(Message.LoadFrom<SubsystemRequestMessage>(message));
				break;
			case "window-change":
				HandleMessage(Message.LoadFrom<WindowChangeMessage>(message));
				break;
			default:
				HandleClientSpecificRequest(message);
				break;
		}
	}

	/// <summary>
	/// Handles the channel requests that are specific to a client rather than part of RFC 4254.
	/// </summary>
	/// <exception cref="SshConnectionException">The request type is not one this server knows.</exception>
	private void HandleClientSpecificRequest(ChannelRequestMessage message)
	{
		switch (message.RequestType)
		{
			case "simple@putty.projects.tartarus.org":
				//https://tartarus.org/~simon/putty-snapshots/htmldoc/AppendixF.html
				if (message.WantReply)
				{
					SendChannelSuccessMessage(FindChannelByServerId<SessionChannel>(message.RecipientChannel));
				}

				break;
			case "winadj@putty.projects.tartarus.org":
				//https://tartarus.org/~simon/putty-snapshots/htmldoc/AppendixF.html
				SendChannelFailureMessage(FindChannelByServerId<SessionChannel>(message.RecipientChannel));
				break;
			case "auth-agent-req@openssh.com":
				// https://github.com/openssh/openssh-portable/blob/V_8_0_P1/session.c#L2225
				break;
			default:
				if (message.WantReply)
				{
					_session.SendMessage(new ChannelFailureMessage
					{
						RecipientChannel = FindChannelByServerId<Channel>(message.RecipientChannel).ClientChannelId
					});
				}

				throw new SshConnectionException(string.Format("Unknown request type: {0}.", message.RequestType));
		}
	}

	private void HandleMessage(EnvMessage message)
	{
		var channel = FindChannelByServerId<SessionChannel>(message.RecipientChannel);

		OnEnvReceived(new EnvironmentArgs(channel, message.Name!, message.Value!, _auth!));

		if (message.WantReply)
		{
			SendChannelSuccessMessage(channel);
		}
	}

	private void HandleMessage(PtyRequestMessage message)
	{
		var channel = FindChannelByServerId<SessionChannel>(message.RecipientChannel);

		OnPtyReceived(
			new PtyArgs(channel,
				message.Terminal,
				message.heightPx,
				message.heightRows,
				message.widthPx,
				message.widthChars,
				message.modes, _auth!));

		if (message.WantReply)
		{
			SendChannelSuccessMessage(channel);
		}
	}

	private void HandleMessage(ChannelDataMessage message)
	{
		var channel = FindChannelByServerId<Channel>(message.RecipientChannel);
		channel.OnData(message.Data!);
	}

	private void HandleMessage(ChannelWindowAdjustMessage message)
	{
		var channel = FindChannelByServerId<Channel>(message.RecipientChannel);
		channel.ClientAdjustWindow(message.BytesToAdd);
	}

	private void HandleMessage(ChannelEofMessage message)
	{
		var channel = FindChannelByServerId<Channel>(message.RecipientChannel);
		channel.OnEof();
	}

	private void HandleMessage(ChannelCloseMessage message)
	{
		var channel = FindChannelByServerId<Channel>(message.RecipientChannel);
		channel.OnClose();
	}

	private void HandleMessage(SessionOpenMessage message) => CreateSessionChannel(message);

	private void RaiseCommandOpened(SessionChannel channel, string commandType, string? command)
	{
		OnCommandOpened(new CommandRequestedArgs(channel, commandType, command!, _auth!));
	}

	private void SendChannelSuccessMessage(SessionChannel channel)
	{
		_session.SendMessage(new ChannelSuccessMessage { RecipientChannel = channel.ClientChannelId });
	}

	private void SendChannelFailureMessage(SessionChannel channel)
	{
		_session.SendMessage(new ChannelFailureMessage { RecipientChannel = channel.ClientChannelId });
	}

	private void HandleForwardedTcpIpMessage(ForwardedTcpIpMessage message)
	{
		var channel = CreateSessionChannel(message);
		RaiseTcpForward(channel, message.Address!, (int)message.Port, message.OriginatorIPAddress!, (int)message.OriginatorPort);
	}

	private void HandleDirectTcpIpMessage(DirectTcpIpMessage message)
	{
		var channel = CreateSessionChannel(message);
		RaiseTcpForward(channel, message.Host, (int)message.Port, message.OriginatorIPAddress, (int)message.OriginatorPort);
	}

	private void RaiseTcpForward(SessionChannel channel, string host, int port, string originatorAddress, int originatorPort)
	{
		OnTcpForwardRequest(new TcpRequestArgs(channel, host, port, originatorAddress, originatorPort, _auth!));
	}

	private SessionChannel CreateSessionChannel(ChannelOpenMessage message)
	{
		var channel = new SessionChannel(
			this,
			message.SenderChannel,
			message.InitialWindowSize,
			message.MaximumPacketSize,
			(uint)Interlocked.Increment(ref _serverChannelCounter));

		lock (_lock)
			_channels.Add(channel);

		SendChannelOpenConfirmation(channel);
		return channel;
	}

	private void SendChannelOpenConfirmation(SessionChannel channel)
	{
		_session.SendMessage(new ChannelOpenConfirmationMessage
		{
			RecipientChannel = channel.ClientChannelId,
			SenderChannel = channel.ServerChannelId,
			InitialWindowSize = channel.ServerInitialWindowSize,
			MaximumPacketSize = channel.ServerMaxPacketSize
		});
	}

	private void HandleMessage(ShellRequestMessage message)
	{
		var channel = FindChannelByServerId<SessionChannel>(message.RecipientChannel);

		if (message.WantReply)
		{
			SendChannelSuccessMessage(channel);
		}

		RaiseCommandOpened(channel, "shell", null!);
	}

	private void HandleMessage(CommandRequestMessage message)
	{
		var channel = FindChannelByServerId<SessionChannel>(message.RecipientChannel);

		if (message.WantReply)
		{
			SendChannelSuccessMessage(channel);
		}

		RaiseCommandOpened(channel, "exec", message.Command!);
	}

	private void HandleMessage(SubsystemRequestMessage message)
	{
		var channel = FindChannelByServerId<SessionChannel>(message.RecipientChannel);

		if (message.WantReply)
		{
			SendChannelSuccessMessage(channel);
		}

		RaiseCommandOpened(channel, "subsystem", message.Name!);
	}

	private void HandleMessage(WindowChangeMessage message)
	{
		var channel = FindChannelByServerId<SessionChannel>(message.RecipientChannel);

		OnWindowChange(new WindowChangeArgs(channel, message.WidthColumns, message.HeightRows, message.WidthPixels, message.HeightPixels));
	}

	private void OnCommandOpened(CommandRequestedArgs args)
	{
		var handler = CommandOpened;
		handler?.Invoke(_session, args);
	}

	private void OnEnvReceived(EnvironmentArgs args)
	{
		var handler = EnvReceived;
		handler?.Invoke(_session, args);
	}

	private void OnPtyReceived(PtyArgs args)
	{
		var handler = PtyReceived;
		handler?.Invoke(_session, args);
	}

	private void OnTcpForwardRequest(TcpRequestArgs args)
	{
		var handler = TcpForwardRequest;
		handler?.Invoke(_session, args);
	}

	private void OnWindowChange(WindowChangeArgs args)
	{
		var handler = WindowChange;
		handler?.Invoke(_session, args);
	}

	private T FindChannelByServerId<T>(uint id) where T : Channel
	{
		lock (_lock)
		{
			return _channels.FirstOrDefault(x => x.ServerChannelId == id) is not T channel
				? throw new SshConnectionException(string.Format("Invalid server channel id {0}.", id), DisconnectReason.ProtocolError)
				: channel;
		}
	}

	internal void RemoveChannel(Channel channel)
	{
		lock (_lock)
		{
			_channels.Remove(channel);
		}
	}
}
