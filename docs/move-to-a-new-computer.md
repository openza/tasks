# Move to a new computer

There are two ways to move Openza Tasks. Use the first if you have Personal Cloud, and the second if you don't.

Keep the old computer until you have checked the new one. Moving never deletes tasks from the old computer.

## With Personal Cloud

**On the old computer**

1. Choose **Sync**.
2. Open **Settings**. Personal Cloud should say **Connected**. Anything else can mean that some changes are only on this computer:
   - **Changes waiting**: sync again until nothing is waiting.
   - **Needs a decision**: the same task was changed in two places. Choose which version to keep under **Sync conflicts**, then sync again.
3. Write down your Todoist rules, if you use them. They are in **Settings → App connections → Todoist → Rules**.

**On the new computer**

4. Install Openza Tasks, and do not add or import tasks yet. If this computer already has tasks, read [If the new computer already has tasks](#if-the-new-computer-already-has-tasks) first.
5. In a browser, open your Personal Cloud, go to **Settings** and choose **Pair a desktop**. You get a one-time code.
6. In Openza Tasks, open **Settings** and choose **Set up Personal Cloud → Pair existing cloud**. Enter the address and the code.
7. Wait for the first sync to finish. Then compare a few projects and task counts with the old computer.
8. Work through **Finish setting up this computer** in Settings. It lists only what this computer still lacks:
   - turn on automatic sync, if you want it;
   - connect Todoist and Microsoft To Do again. **Connected** doesn't list tasks that your Personal Cloud has already brought to this computer;
   - add your Todoist rules again;
   - connect GitHub again, if you create issues from tasks;
   - connect OneDrive and turn on backup again.

**When the new computer is right**

9. On the old computer, sync once more and check that Settings still says **Connected**, with no changes waiting and no conflicts. Conflicting edits that you haven't decided on exist only there.
10. If you no longer use the old computer, open **Settings → Manage Personal Cloud** on it and choose **Disconnect**. If you don't have it any more, revoke it in your Personal Cloud's Web settings.

Tasks that the old computer added from Todoist or Microsoft To Do stay tied to that computer while it is connected. Once you disconnect or revoke it, the next sync on a computer connected to the same Todoist or Microsoft To Do account takes them over, and that computer keeps them up to date from then on. This needs an up-to-date Personal Cloud; with an older one, the new computer may not be able to update all their details from the app.

### If the new computer already has tasks

Before anything is uploaded, the app compares the tasks on this computer with your Personal Cloud. If every task here is already in your Personal Cloud, the first sync just goes on. Otherwise it stops and asks what happens to them:

- **Use my Personal Cloud tasks** replaces the tasks on this computer with your Personal Cloud tasks. Nothing changes on your other computers.
- **Combine both** adds the tasks that are only on this computer to your Personal Cloud and your other computers. A task that came from the same Todoist or Microsoft To Do item in both places is kept once. Spaces and projects with exactly the same name, and a project under the same parent, become one, so you don't get a second "Home". Tasks with only the same title are kept apart; the window shows how many look alike.

The window shows how many tasks each side has, when each last changed and how many look the same. When this computer is clearly older, "Use my Personal Cloud tasks" is marked **Suggested** and selected; otherwise you pick one. **Cancel** unpairs this computer and leaves its tasks as they are. If you close the window, the app waits: open **Settings** and choose **Choose what to do with the tasks on this computer**. Until you choose, nothing is uploaded. Changes you make here in the meantime go to your Personal Cloud with "Combine both"; with "Use my Personal Cloud tasks" they are kept only in the restore point.

Before pairing, and again before your choice is applied, the app saves a restore point of the tasks on this computer, marked **Before pairing** under **Settings → Data and recovery → Restore**. They are kept until you delete them. To go back to those tasks, disconnect Personal Cloud and restore one. If a copy can't be saved, for example because the disk is full, nothing changes. A restore point stays inside the app, so for a copy you can keep elsewhere, choose **Export backup file** in the window, or in **Settings → Data and recovery**.

**Later.** To make this computer's tasks match your Personal Cloud at any time, open **Settings → Manage Personal Cloud** and choose **Replace…** next to **Replace this computer's tasks**, or run `openza personal-cloud replace-tasks`. The app first shows how many tasks on this computer will be removed, including any in Recently deleted, and how many will be added. It saves a restore point marked **Before replacing tasks**, kept until you delete it, then replaces the tasks. Nothing is uploaded and nothing changes on your other computers. To get the earlier tasks back, disconnect Personal Cloud, restore that point, then pair again and choose **Combine both**; edits made after the replacement are lost in that restore. It waits until nothing on this computer is still to be sent: if the first sync hasn't finished, a conflict is open, or changes wait for Personal Cloud, Todoist or Microsoft To Do, sync first and try again.

With an older Personal Cloud that can't send its tasks in parts, the app can't compare first: pairing adds the tasks on this computer to your Personal Cloud, and the same task can then appear twice.

## Without Personal Cloud

**On the old computer**

1. Sync your connected apps, so that finished tasks reach Todoist and Microsoft To Do.
2. Open **Settings → Data and recovery** and make a backup in one of these ways:
   - choose **Export backup file**, and save it on a USB drive or in a synced folder;
   - or connect **OneDrive backup** and choose **Back up now**. If you use a passphrase, you need it on the new computer.
3. Write down which apps you connected. Sign-ins are never part of a backup.

A restore point is not enough. It stays inside the app on the old computer.

If the old computer was connected to Personal Cloud, a backup restores its tasks but not the connection. The first way is better, because the cloud also has changes made after the backup.

**On the new computer**

4. Install the same version of Openza Tasks as on the old computer, or a newer one. Do not restore a backup into an older version than the one that made it.
5. Open **Settings → Data and recovery → Restore**. Choose **Restore from file**, or connect OneDrive and choose the backup from the list. This replaces the tasks on the new computer. The app saves a restore point of them first.
6. Read the message after the restore. If the old computer was connected to Personal Cloud, it says to connect Personal Cloud again before you make changes.
7. Connect Todoist, Microsoft To Do and GitHub again. If changes were still waiting for Todoist or Microsoft To Do, open **Sync** and choose **Send** or **Discard** for each one under **Changes not sent to connected apps**. **Send** appears only when a change can be sent; the list says what is missing, such as a sync first.
8. Turn on automatic sync and OneDrive backup, if you want them.

After that, use only one of the two computers for your tasks. Without Personal Cloud, changes on one do not reach the other.

## What comes over

| | Pairing with Personal Cloud | Restoring a backup |
| --- | --- | --- |
| Tasks, notes, dates, status and priority | Yes | Yes |
| Spaces and projects | Yes | Yes |
| Label names | Yes | Yes |
| Label colors and descriptions | No | Yes |
| Reminders | No | Yes |
| Time entries | No | Yes |
| GitHub issue links | No | Yes |
| Todoist rules for labels and Spaces | No | Yes |
| Tasks you skipped in Connected | Yes, see below | Yes |
| Sign-ins for Todoist, Microsoft To Do and GitHub | No | No |
| OneDrive backup setup | No | No |
| Theme, views and window size | No | No |
| Automatic sync choice | No | No |

Each computer shows notifications only for the reminders it holds.

Skipped tasks in Connected stay skipped on every computer. When Todoist or Microsoft To Do is connected on two computers, one of them shares the app's tasks with Personal Cloud. A task you skip or unskip on the other computer is skipped or unskipped there too, after both have synced, and the other way round. A task you skipped on a computer before pairing stays skipped and is skipped everywhere.

## See also

- [Backup and release channels](backup-and-release-channels.md)
- [Personal Cloud first sync](personal-cloud-initial-sync.md)
- [Personal Cloud and connected apps](personal-cloud-provider-bridge.md)
