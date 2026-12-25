using Android.App;
using Android.App.Job;
using Android.Content;
using static MailLabs.Strings;

namespace MailLabs;

/// <summary>
/// Mail while Mail Labs isn't open: Android runs <see cref="SyncJob"/> about every 15 minutes (its shortest period)
/// when there is a network, and new mail that stays in an inbox is a notification. While the app is open its own
/// sync runs (Mailer.Start) and the notifications come from there.
/// </summary>
static class Background
{
    const string Channel = "new-mail";
    const int JobId = 1;
    static bool booted;
    static readonly Lock gate = new();

    /// <summary>The core started once per process, by the app or by the job, whichever comes first.</summary>
    public static Settings Boot()
    {
        lock (gate)
        {
            if (booted) return Mailer.S;
            AndroidSecrets.Use();
            Store.Init();
            var s = Settings.Load();
            Strings.Use(s.Language);
            Strings.UseCulture();
            Mailer.KeepNewest = 20;   // the lists whole, the messages as they are opened
            Mailer.NewMail += Notify;
            Mailer.Start(s);
            booted = true;
            return s;
        }
    }

    public static void Schedule(Context context)
    {
        var jobs = (JobScheduler)context.GetSystemService(Context.JobSchedulerService)!;
        if (jobs.GetPendingJob(JobId) is not null) return;
        jobs.Schedule(new JobInfo.Builder(JobId, new ComponentName(context, Java.Lang.Class.FromType(typeof(SyncJob))))
            .SetRequiredNetworkType(NetworkType.Any)
            .SetPeriodic(15 * 60 * 1000)
            .SetPersisted(true)   // after a restart too
            .Build());
    }

    /// <summary>One for each message, which opens it. Android gathers them, so it is done here, by account, under one that opens the account's inbox.</summary>
    internal static void Notify(string account, List<Msg> items)
    {
        var context = Android.App.Application.Context;
        Manager.CreateNotificationChannel(new NotificationChannel(Channel, T("New mail"), NotificationImportance.Default));
        Notification.Builder New() => new Notification.Builder(context, Channel).SetSmallIcon(Android.Resource.Drawable.SymActionEmail).SetSubText(account)
            .SetGroup(account).SetGroupAlertBehavior(NotificationGroupAlertBehavior.Summary);   // one sound, however many
        PendingIntent Open(Msg m, bool list)
        {
            var intent = new Intent(context, typeof(MainActivity)).SetFlags(ActivityFlags.SingleTop).PutExtra(MainActivity.Message, m.Id).PutExtra(MainActivity.InList, list);
            // The number apart for each: Android gives the same one back for intents that differ only in their extras.
            return PendingIntent.GetActivity(context, (int)(list ? -m.Id : m.Id), intent, PendingIntentFlags.Immutable | PendingIntentFlags.UpdateCurrent)!;
        }
        foreach (var m in items.Take(10))   // Android shows an app 50 at most
            Manager.Notify((int)m.Id, New().SetContentTitle(m.Sender).SetContentText(m.ShownSubject).SetContentIntent(Open(m, false)).SetAutoCancel(true).Build());
        Manager.Notify(account, 0, New().SetGroupSummary(true).SetContentIntent(Open(items[0], true)).SetAutoCancel(true).Build());
    }

    static NotificationManager Manager => (NotificationManager)Android.App.Application.Context.GetSystemService(Context.NotificationService)!;

    /// <summary>A message opened in the app: its notification has nothing left to say, nor has the account's when it was the last under it.</summary>
    public static void Read(long message)
    {
        var shown = Manager.GetActiveNotifications() ?? [];
        if (shown.FirstOrDefault(x => x.Id == (int)message && x.Tag is null)?.Notification?.Group is { } group
            && shown.Count(x => x.Tag is null && x.Notification?.Group == group) == 1) Manager.Cancel(group, 0);
        Manager.Cancel((int)message);
    }
}

[Service(Permission = "android.permission.BIND_JOB_SERVICE", Exported = true)]
public class SyncJob : JobService
{
    CancellationTokenSource? stop;

    public override bool OnStartJob(JobParameters? job)
    {
        stop = new CancellationTokenSource(TimeSpan.FromMinutes(8));   // Android gives a job about 10
        _ = Task.Run(async () =>
        {
            try
            {
                Background.Boot();
                await Mailer.Check(null, stop.Token);   // new mail is announced on the way (Mailer.NewMail)
            }
            catch (OperationCanceledException) { }   // out of time: the next run goes on from here
            JobFinished(job, false);
        });
        return true;
    }

    public override bool OnStopJob(JobParameters? job)
    {
        stop?.Cancel();
        return true;
    }
}
