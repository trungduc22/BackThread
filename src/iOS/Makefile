ARCHS = arm64
ifeq ($(IOS15),1)
TARGET = iphone:clang:latest:15.0
else
TARGET = iphone:clang:latest:12.0
endif
include $(THEOS)/makefiles/common.mk
APPLICATION_NAME = BackThread
BackThread_FILES = UI/main.m UI/BTTheme.m UI/BTVideoSurfaceView.m UI/BTPortalSurfaceView.m UI/BTFloatingMediaDock.m UI/BTCompanionSurfaceView.m UI/BTNowPlayingView.m UI/BTQuickActionsView.m UI/BTSettingsTableViewController.m UI/BTActivityTableViewController.m UI/BTNotificationOverlayView.m UI/BTViewController.m Media/BTBufferedMediaEngine.m Media/BTDirectMediaPlayer.m Media/BTYouTubeEmbedController.m Agent/BTAgent.m Sensors/BTSensorPod.m Transport/BTOmniPushProvisioner.m Transport/BTWifiClient.m Worker/BTWorkerEngine.m AudioReceiver/BTAudioSessionCoordinator.m AudioReceiver/BTAudioReceiver.m AudioReceiver/BTPcmRing.c ../Shared/Protocol/bt_wire.c
BackThread_FRAMEWORKS = UIKit Foundation AVFoundation AVKit CoreMedia AudioToolbox MediaPlayer WebKit Security Network ImageIO CoreGraphics QuartzCore SystemConfiguration CoreMotion
BackThread_WEAK_FRAMEWORKS = PDFKit Vision Speech
BackThread_LIBRARIES = z
BackThread_CFLAGS = -Wall -Wextra -Werror -Werror=unguarded-availability-new
BackThread_OBJCFLAGS = -fobjc-arc -fblocks
BackThread_INSTALL_PATH = /Applications
BackThread_RESOURCE_DIRS = Resources
include $(THEOS_MAKE_PATH)/application.mk

after-stage::
	install -d "$(THEOS_STAGING_DIR)/DEBIAN"
	printf '#!/bin/sh\nuicache -p /Applications/BackThread.app 2>/dev/null || uicache 2>/dev/null || true\n' > "$(THEOS_STAGING_DIR)/DEBIAN/postinst"
	chmod 0755 "$(THEOS_STAGING_DIR)/DEBIAN/postinst"
