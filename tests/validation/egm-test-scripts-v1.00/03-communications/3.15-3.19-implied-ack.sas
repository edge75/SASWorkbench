# Chapter 3, sections 3.15 to 3.19 - what counts as an acknowledgement.
#
# SAS has no acknowledgement byte. A machine learns that the host received its last reply from the
# next poll it sees: any poll that is not a repeat of the one just answered is an acknowledgement,
# and a repeat is a refusal. These five cases enumerate the four shapes that acknowledge - a
# general poll after a long one, a different long poll, a long poll after a general one, and a poll
# to somebody else or to everybody.
#
# They need the host to put an exact sequence of named polls on the line and nothing else, which
# `host poll sequence` gives them: the timer and its synchronisation polls stop, and the case
# sends each poll itself. The ones that can make their exceptions here - doors and the service
# button - run; the rest need a hand pay or a power cycle.

# A general poll to the machine's own address acknowledges the long poll it just answered.
test "3.15 a general poll acknowledges a long poll" {
  tag @egm-test-scripts @chapter-3 @needs-stimulus
  requires host.poll_sequence, stimulus.door.main, stimulus.button.service, stimulus.settle
  requires decoder.lp1F

  host connect loopback address 01
  host poll every 200ms
  host expect link up within 30s
  host send lp 4C with validation_id=1 sequence_number=1 when egm.validation == secure_enhanced
  egm settle
  # A machine that has just started is still reporting; only the first case of a run waits.
  host warm up 20s
  host forget exceptions within 2s

  # The line is the case's from here: the four exceptions wait in the queue until it polls.
  host poll sequence
  host send sync
  egm door main open
  egm door main close
  egm press service
  egm press service

  # Making them can take longer than a loop break, so the machine is synchronised again first.
  host send sync
  # Step 3: a poll to 00 and the identification poll establish communication.
  host send lp 1F

  # Step 4: each identification poll is answered, and each general poll after it draws the next
  # of the four in the order they happened.
  host send gp draws slot_door_opened
  host send lp 1F
  host send gp draws slot_door_closed
  host send lp 1F
  host send gp draws change_lamp_on
  host send lp 1F
  host send gp draws change_lamp_off
  host send lp 1F

  # Step 5: and then no activity.
  host send gp draws nothing
  host send lp 1F
}

# A different long poll acknowledges the one before it, and the hand pay information proves it -
# read once it carries the amount, read again after the acknowledgement it comes back zeroed.
test "3.16 a different long poll acknowledges the one before it" {
  tag @egm-test-scripts @chapter-3 @needs-stimulus
  requires host.poll_sequence, stimulus.handpay, stimulus.handpay.reset, stimulus.settle
  requires decoder.lp1B, decoder.lp1F

  host connect loopback address 01
  host poll every 200ms
  host expect link up within 30s
  host send lp 4C with validation_id=1 sequence_number=1 when egm.validation == secure_enhanced
  egm settle
  # A machine that has just started is still reporting; only the first case of a run waits.
  host warm up 20s
  host forget exceptions within 2s

  # The line is the case's from here: the hand pay waits in the queue until it polls.
  host poll sequence
  host send sync
  egm handpay 2000
  host wait 2s

  # Step 1: establish communication.
  host send sync
  host send lp 1F

  # Step 2: the general poll draws hand pay pending, and the hand pay poll carries the amount.
  host send gp draws handpay_is_pending
  host send lp 1B
  host expect field amount of lp 1B != 0

  # Step 3: the identification poll acknowledges the reading, so the next one is all zeros.
  host send lp 1F
  host send lp 1B
  # All zeros is the hand pay queue rule (SAS 6.02 7.8.1); libsas answers it from v5.4.6.14 (quixantplc/libsas#258).
  host expect field amount of lp 1B == 0
  host expect field level of lp 1B == 0

  # Pay it, so the next case finds a machine that is not locked up.
  host poll every 200ms
  egm handpay reset
  host expect exception handpay_was_reset within 15s
}

# The mirror of 3.15: a long poll acknowledges the general poll that carried an exception.
test "3.17 a long poll acknowledges a general poll" {
  tag @egm-test-scripts @chapter-3 @needs-stimulus
  requires host.poll_sequence, stimulus.door.main, stimulus.button.service, stimulus.settle
  requires decoder.lp1F, decoder.lp7E

  host connect loopback address 01
  host poll every 200ms
  host expect link up within 30s
  host send lp 4C with validation_id=1 sequence_number=1 when egm.validation == secure_enhanced
  egm settle
  # A machine that has just started is still reporting; only the first case of a run waits.
  host warm up 20s
  host forget exceptions within 2s

  # The line is the case's from here: the four exceptions wait in the queue until it polls.
  host poll sequence
  host send sync
  egm door main open
  egm door main close
  egm press service
  egm press service

  # Making them can take longer than a loop break, so the machine is synchronised again first.
  host send sync
  # Step 3: a poll to 00 and the identification poll establish communication.
  host send lp 1F

  # Step 4: the date and time poll between two general polls is what lets the second move on.
  host send lp 7E
  host send gp draws slot_door_opened
  host send lp 7E
  host send gp draws slot_door_closed
  host send lp 7E
  host send gp draws change_lamp_on
  host send lp 7E
  host send gp draws change_lamp_off

  # Step 5: date and time, no activity, date and time.
  host send lp 7E
  host send gp draws nothing
  host send lp 7E

  note "The document also has each date and time reply carry the current time; this build cannot compare a reply's time with the clock, so only that each was answered is asserted."
}

# A poll addressed to a different machine acknowledges as well, and must not be answered.
test "3.18 a poll to another machine acknowledges" {
  tag @egm-test-scripts @chapter-3 @needs-stimulus
  requires host.poll_sequence, stimulus.handpay, stimulus.handpay.reset, stimulus.door.main
  requires stimulus.button.service, stimulus.settle
  requires decoder.lp1B, decoder.lp1F, decoder.lp7E

  host connect loopback address 01
  host poll every 200ms
  host expect link up within 30s
  host send lp 4C with validation_id=1 sequence_number=1 when egm.validation == secure_enhanced
  egm settle
  # A machine that has just started is still reporting; only the first case of a run waits.
  host warm up 20s
  host forget exceptions within 2s

  # The four exceptions first, then the hand pay, which goes ahead of them all.
  host poll sequence
  host send sync
  egm door main open
  egm door main close
  egm press service
  egm press service
  egm handpay 2000
  host wait 2s

  # Step 1: establish communication.
  host send sync
  host send lp 1F

  # Step 2: the reading, a date and time poll to another machine, the reading again. The foreign
  # poll is not answered, and it acknowledged the first reading, so the second is all zeros.
  host send gp draws handpay_is_pending
  host send lp 1B
  host expect field amount of lp 1B != 0
  host send lp 7E to 7F
  host send lp 1B
  # All zeros is the hand pay queue rule (SAS 6.02 7.8.1); libsas answers it from v5.4.6.14 (quixantplc/libsas#258).
  host expect field amount of lp 1B == 0
  host send lp 7E to 7F

  # Step 3: the machine's own general polls draw the queue in order; the foreign polls between
  # them are not answered and move it on.
  host send gp draws slot_door_opened
  host send gp draws silence to 7F
  host send gp draws slot_door_closed
  host send lp 7E to 7F
  host send gp draws change_lamp_on
  host send gp draws silence to 7F
  host send gp draws change_lamp_off

  host poll every 200ms
  egm handpay reset
  host expect exception handpay_was_reset within 15s

  note "The note the hand pay was made with is reported after the change lamp; what it is reported as depends on the machine's reporting, so it is left to the round."
}

# A global broadcast - a poll to address 00 - acknowledges too, which is the case that makes this
# host's own synchronisation poll impossible to keep off the line.
test "3.19 a global broadcast acknowledges" {
  tag @egm-test-scripts @chapter-3 @needs-stimulus @destructive
  requires host.poll_sequence, stimulus.handpay, stimulus.handpay.reset, stimulus.button.service
  requires stimulus.settle
  requires decoder.lp1B, decoder.lp1F, decoder.lp7F

  host connect loopback address 01
  host poll every 200ms
  host expect link up within 30s
  host send lp 4C with validation_id=1 sequence_number=1 when egm.validation == secure_enhanced
  egm settle
  # A machine that has just started is still reporting; only the first case of a run waits.
  host warm up 20s
  host forget exceptions within 2s

  # Change lamp on and off, then the hand pay, which goes ahead of them.
  host poll sequence
  host send sync
  egm press service
  egm press service
  egm handpay 2000
  host wait 2s
  host send sync
  host send lp 1F

  # The reading, a date and time sent to 00, the reading again: the broadcast is not answered and
  # it acknowledged the first reading, so the second is all zeros.
  host send gp draws handpay_is_pending
  host send lp 1B
  host expect field amount of lp 1B != 0
  host send lp 7F data clock+2d to 00
  host send lp 1B
  # All zeros is the hand pay queue rule (SAS 6.02 7.8.1); libsas answers it from v5.4.6.14 (quixantplc/libsas#258).
  host expect field amount of lp 1B == 0
  host send lp 7F data clock+2d to 00

  # The broadcast between the machine's own general polls moves the queue on and is never answered.
  host send gp draws change_lamp_on
  host send lp 7F data clock+2d to 00
  host send gp draws change_lamp_off

  host poll every 200ms
  egm handpay reset
  host expect exception handpay_was_reset within 15s

  note "The note the hand pay was made with is reported after the change lamp; what it is reported as depends on the machine's reporting, so it is left to the round."
  note "The broadcast sets the machine's clock to the day after tomorrow, hence destructive; the host puts the real time back when the case ends."
}
