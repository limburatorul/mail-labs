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

    static void Notify(string account, List<Msg> items)
    {
        var context = Android.App.Application.Context;
        var manager = (NotificationManager)context.GetSystemService(Context.NotificationService)!;
        manager.CreateNotificationChannel(new NotificationChannel(Channel, T("New mail"), NotificationImportance.Default));
        var open = PendingIntent.GetActivity(context, 0, new Intent(context, typeof(MainActivity)).SetFlags(ActivityFlags.SingleTop), PendingIntentFlags.Immutable);
        var (from, subject) = (items[0].Sender, items[0].ShownSubject);
        var n = new Notification.Builder(context, Channel)
            .SetSmallIcon(Android.Resource.Drawable.SymActionEmail)
            .SetContentTitle(items.Count == 1 ? from : N(items.Count, "{0} new message", "{0} new messages") + " · " + account)
            .SetContentText(items.Count == 1 ? subject : string.Join(", ", items.Select(x => x.Sender).Distinct().Take(4)))
            .SetContentIntent(open)
            .SetAutoCancel(true)
            .Build();
        manager.Notify(account.GetHashCode(), n);   // one per account, replaced by its next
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
