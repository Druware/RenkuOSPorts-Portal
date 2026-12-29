/*
 * Runs the build worker without the window and the settings file, for baseline-test.sh: it stops the worker a few
 * polls after the first job, unless the worker pauses (and so exits) by itself. The worker logs to stdout.
 * Usage: worker_run <server> <tree> <haikuporter> <work dir>
 * MIT License.
 */
#include "../Builder.h"

#include <Looper.h>
#include <OS.h>


class Target : public BLooper {
public:
	Worker* worker = nullptr;
	sem_id exited = create_sem(0, "worker exited");

	void MessageReceived(BMessage* message) override
	{
		if (message->what == MSG_WORKER_EXITED)
			release_sem(exited);
		else if (message->what == MSG_RESULT) {
			snooze(2200000);
			worker->Stop();
		}
	}
};


int
main(int argc, char** argv)
{
	if (argc != 5)
		return 2;
	Settings settings;
	settings.server = argv[1];
	settings.clientId = "c1";
	settings.secret = "s3cret";
	settings.treePath = argv[2];
	settings.haikuporter = argv[3];
	settings.workDir = argv[4];
	settings.pollSeconds = 1;
	Target* target = new Target();
	Worker worker(BMessenger(target, target));
	target->worker = &worker;
	target->Run();
	worker.Start(settings);
	if (acquire_sem_etc(target->exited, 1, B_RELATIVE_TIMEOUT, 60 * 1000000LL) != B_OK)
		return 1;
	worker.WaitForExit();
	return 0;
}
