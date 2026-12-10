/*
 * RenkuPorts Builder: the Deskbar tray item. The Deskbar loads the application binary as an add-on and calls
 * instantiate_deskbar_item(), so this code runs in the Deskbar's team: it talks to the application only through
 * BMessenger(APP_SIGNATURE) and must not use be_app. The lamp flashes while a job is building; otherwise the icon is
 * greyed out.
 * MIT License.
 */
#include "Builder.h"

#include <algorithm>

#include <Bitmap.h>
#include <File.h>
#include <IconUtils.h>
#include <MenuItem.h>
#include <MessageRunner.h>
#include <PopUpMenu.h>
#include <Resources.h>
#include <Roster.h>
#include <View.h>
#include <Window.h>

#include <image.h>

enum {
	MSG_TRAY_POLL = 'tpol', MSG_TRAY_FLASH = 'tfla', MSG_TRAY_QUIT = 'tqui'
};

static const bigtime_t kPollInterval = 2000000;
static const bigtime_t kFlashInterval = 500000;


/** Exported: the Deskbar archives the item and re-instantiates it by class name from this image. */
class _EXPORT DeskbarView : public BView {
public:
	DeskbarView(BRect frame);
	DeskbarView(BMessage* archive);
	~DeskbarView() override;
	static BArchivable* Instantiate(BMessage* archive);
	status_t Archive(BMessage* archive, bool deep = true) const override;
	void AttachedToWindow() override;
	void DetachedFromWindow() override;
	void Draw(BRect updateRect) override;
	void MouseDown(BPoint where) override;
	void MessageReceived(BMessage* message) override;

private:
	void _LoadIcons();
	void _SetBuilding(bool building);
	void _ShowWindow();

	BBitmap *fLit = NULL, *fDark = NULL, *fGrey = NULL;
	BMessageRunner *fPoll = NULL, *fFlash = NULL;
	bool fReplied = true;	//!< the last state query was answered
	bool fBuilding = false, fRunning = false, fPaused = false, fAppRunning = false, fLampOn = true;
};


/** The image this code was loaded from: the application binary, also when the Deskbar loaded it. */
static status_t
our_image(image_info& info)
{
	int32 cookie = 0;
	while (get_next_image_info(B_CURRENT_TEAM, &cookie, &info) == B_OK) {
		if ((addr_t)our_image >= (addr_t)info.text && (addr_t)our_image < (addr_t)info.text + info.text_size)
			return B_OK;
	}
	return B_ERROR;
}


static BBitmap*
load_icon(BResources& resources, const char* name, float size)
{
	size_t length;
	const void* data = resources.LoadResource(B_VECTOR_ICON_TYPE, name, &length);
	BBitmap* bitmap = new BBitmap(BRect(0, 0, size - 1, size - 1), B_RGBA32);
	if (data == NULL || bitmap->InitCheck() != B_OK
		|| BIconUtils::GetVectorIcon((const uint8*)data, length, bitmap) != B_OK) {
		delete bitmap;
		return NULL;
	}
	return bitmap;
}


/** A desaturated, faded copy of @p source (B_RGBA32, so the bytes are B, G, R, A). */
static BBitmap*
greyed(const BBitmap* source)
{
	BBitmap* bitmap = new BBitmap(source);
	uint8* bits = (uint8*)bitmap->Bits();
	for (size_t i = 0; i < (size_t)bitmap->BitsLength(); i += 4) {
		uint8 grey = 96 + (bits[i] * 29 + bits[i + 1] * 150 + bits[i + 2] * 77) / 256 * 5 / 8;
		bits[i] = bits[i + 1] = bits[i + 2] = grey;
		bits[i + 3] = bits[i + 3] * 3 / 4;
	}
	return bitmap;
}


DeskbarView::DeskbarView(BRect frame)
	:
	BView(frame, TRAY_ITEM_NAME, B_FOLLOW_NONE, B_WILL_DRAW)
{
	_LoadIcons();
}


DeskbarView::DeskbarView(BMessage* archive)
	:
	BView(archive)
{
	_LoadIcons();
}


BArchivable*
DeskbarView::Instantiate(BMessage* archive)
{
	if (!validate_instantiation(archive, "DeskbarView"))
		return NULL;
	return new DeskbarView(archive);
}


status_t
DeskbarView::Archive(BMessage* archive, bool deep) const
{
	status_t status = BView::Archive(archive, deep);
	if (status == B_OK)
		status = archive->AddString("add_on", APP_SIGNATURE);
	if (status == B_OK)
		status = archive->AddString("class", "DeskbarView");
	return status;
}


/** Renders the icons at the view's height from the application binary's resources. */
void
DeskbarView::_LoadIcons()
{
	float size = Bounds().Height() + 1;
	image_info info;
	BFile file;
	BResources resources;
	if (our_image(info) != B_OK || file.SetTo(info.name, B_READ_ONLY) != B_OK
		|| resources.SetTo(&file) != B_OK)
		return;
	fLit = load_icon(resources, "BEOS:ICON", size);
	fDark = load_icon(resources, "BuilderIconDark", size);
	if (fDark != NULL)
		fGrey = greyed(fDark);
}


DeskbarView::~DeskbarView()
{
	delete fLit;
	delete fDark;
	delete fGrey;
}


void
DeskbarView::AttachedToWindow()
{
	AdoptParentColors();
	SetDrawingMode(B_OP_ALPHA);
	SetBlendingMode(B_PIXEL_ALPHA, B_ALPHA_OVERLAY);
	fPoll = new BMessageRunner(BMessenger(this), new BMessage(MSG_TRAY_POLL), kPollInterval);
	BMessage poll(MSG_TRAY_POLL);
	MessageReceived(&poll);
}


void
DeskbarView::DetachedFromWindow()
{
	delete fPoll;
	fPoll = NULL;
	_SetBuilding(false);
}


void
DeskbarView::Draw(BRect updateRect)
{
	BBitmap* icon = !fBuilding ? fGrey : fLampOn ? fLit : fDark;
	if (icon != NULL)
		DrawBitmap(icon, Bounds());
}


/** Starts or stops flashing; the flash timer only exists while a job is building. */
void
DeskbarView::_SetBuilding(bool building)
{
	if (building == fBuilding)
		return;
	fBuilding = building;
	fLampOn = true;
	delete fFlash;
	fFlash = building ? new BMessageRunner(BMessenger(this), new BMessage(MSG_TRAY_FLASH), kFlashInterval) : NULL;
	Invalidate();
}


void
DeskbarView::_ShowWindow()
{
	BMessenger app(APP_SIGNATURE);
	if (app.IsValid())
		app.SendMessage(MSG_SHOW);
	else
		be_roster->Launch(APP_SIGNATURE);
}


void
DeskbarView::MouseDown(BPoint where)
{
	int32 buttons = 0;
	if (Window()->CurrentMessage() != NULL)
		Window()->CurrentMessage()->FindInt32("buttons", &buttons);
	if ((buttons & B_SECONDARY_MOUSE_BUTTON) == 0) {
		_ShowWindow();
		return;
	}

	BPopUpMenu* menu = new BPopUpMenu(B_EMPTY_STRING, false, false);
	menu->SetAsyncAutoDestruct(true);
	menu->SetFont(be_plain_font);
	menu->AddItem(new BMenuItem("Show window", new BMessage(MSG_SHOW)));
	menu->AddSeparatorItem();
	BMenuItem* start = new BMenuItem("Start", new BMessage(MSG_START));
	BMenuItem* pause = new BMenuItem("Pause", new BMessage(MSG_PAUSE));
	BMenuItem* stop = new BMenuItem("Stop", new BMessage(MSG_STOP));
	BMenuItem* quit = new BMenuItem("Quit", new BMessage(MSG_TRAY_QUIT));
	start->SetEnabled(fAppRunning && (!fRunning || fPaused));
	pause->SetEnabled(fAppRunning && fRunning && !fPaused);
	stop->SetEnabled(fAppRunning && fRunning);
	quit->SetEnabled(fAppRunning);
	menu->AddItem(start);
	menu->AddItem(pause);
	menu->AddItem(stop);
	menu->AddSeparatorItem();
	menu->AddItem(quit);
	menu->SetTargetForItems(this);
	ConvertToScreen(&where);
	menu->Go(where, true, true, ConvertToScreen(Bounds()), true);
}


void
DeskbarView::MessageReceived(BMessage* message)
{
	switch (message->what) {
		case MSG_TRAY_POLL:
		{
			BMessenger app(APP_SIGNATURE);
			BMessage query(MSG_QUERY_STATE);
			query.AddMessenger("reply", BMessenger(this));
			bool sent = app.IsValid() && app.SendMessage(&query, (BHandler*)NULL, 0) == B_OK;
			// The application is not running, or did not answer the last query: show idle.
			if (!sent || !fReplied) {
				fAppRunning = fRunning = fPaused = false;
				_SetBuilding(false);
			}
			fReplied = !sent;
			break;
		}
		case MSG_TRAY_STATE:
			fReplied = fAppRunning = true;
			fRunning = message->GetBool("running", false);
			fPaused = message->GetBool("paused", false);
			_SetBuilding(message->GetBool("building", false));
			break;
		case MSG_TRAY_FLASH:
			fLampOn = !fLampOn;
			Invalidate();
			break;
		case MSG_SHOW:
			_ShowWindow();
			break;
		case MSG_START: case MSG_PAUSE: case MSG_STOP:
			BMessenger(APP_SIGNATURE).SendMessage(message->what);
			break;
		case MSG_TRAY_QUIT:
			BMessenger(APP_SIGNATURE).SendMessage(B_QUIT_REQUESTED);
			break;
		default:
			BView::MessageReceived(message);
	}
}


extern "C" _EXPORT BView*
instantiate_deskbar_item(float maxWidth, float maxHeight)
{
	float size = std::min(maxWidth, maxHeight);
	return new DeskbarView(BRect(0, 0, size - 1, size - 1));
}
