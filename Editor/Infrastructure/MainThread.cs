using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;
using UnityEditor;
using UnityEngine;

namespace DTech.Parley.Editor
{
	[InitializeOnLoad]
	internal static class MainThread
	{
		private const int DrainBudget = 4000;

		private static readonly ConcurrentQueue<Action> Queue = new ();
		private static readonly int MainThreadId;
		
		public static bool IsCurrent => Thread.CurrentThread.ManagedThreadId == MainThreadId;

		static MainThread()
		{
			MainThreadId = Thread.CurrentThread.ManagedThreadId;
			EditorApplication.update += Drain;
		}

		public static void Post(Action action)
		{
			if (action != null)
			{
				Queue.Enqueue(action);
			}
		}

		public static async Task InvokeAsync(Action action, CancellationToken token)
		{
			token.ThrowIfCancellationRequested();
			if (IsCurrent)
			{
				action();
				return;
			}

			TaskCompletionSource<bool> completion = new (TaskCreationOptions.RunContinuationsAsynchronously);
			using CancellationTokenRegistration registration = token.Register(() => completion.TrySetCanceled());
			Post(() =>
			{
				if (token.IsCancellationRequested)
				{
					completion.TrySetCanceled();
					return;
				}

				try
				{
					action();
					completion.TrySetResult(true);
				}
				catch (Exception error)
				{
					completion.TrySetException(error);
				}
			});
			await completion.Task;
		}

		private static void Drain()
		{
			int budget = DrainBudget;
			while (budget-- > 0 && Queue.TryDequeue(out Action action))
			{
				try
				{
					action();
				}
				catch (Exception exception)
				{
					Debug.LogException(exception);
				}
			}
		}
	}
}
